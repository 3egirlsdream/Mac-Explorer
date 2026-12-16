use macexplorer_plugin_sdk::*;
use serde_json::json;
use std::fs;

export_plugin!(handle);

fn handle(action: &str, req_bytes: &[u8]) -> Result<Vec<u8>, String> {
    let invocation: PluginInvocation =
        serde_json::from_slice(req_bytes).map_err(|e| format!("Invalid invocation: {e}"))?;
    match action {
        "prepare" => serde_json::to_vec(&prepare(&invocation)?).map_err(|e| e.to_string()),
        "execute" => serde_json::to_vec(&execute(&invocation)?).map_err(|e| e.to_string()),
        _ => Err(format!("Unsupported action: {action}")),
    }
}

fn display_name(file: &PluginFile) -> String {
    file.file_name
        .clone()
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| file.path.rsplit('/').next().unwrap_or(&file.path).to_string())
}

fn prepare(inv: &PluginInvocation) -> Result<PluginPreparation, String> {
    if inv.command_id == "copy-text" {
        return Ok(PluginPreparation {
            form: Some(PluginFormSchema {
                title: "生成文本副本".to_string(),
                submit_label: Some("生成".to_string()),
                fields: vec![
                    PluginFormField {
                        id: "suffix".to_string(),
                        field_type: "text".to_string(),
                        label: "文件名后缀".to_string(),
                        default: Some(json!("_copy")),
                        required: true,
                        ..Default::default()
                    },
                    PluginFormField {
                        id: "uppercase".to_string(),
                        field_type: "toggle".to_string(),
                        label: "将英文字母转为大写".to_string(),
                        default: Some(json!(false)),
                        ..Default::default()
                    },
                ],
                ..Default::default()
            }),
            ..Default::default()
        });
    }
    Ok(PluginPreparation::default())
}

fn execute(inv: &PluginInvocation) -> Result<PluginResult, String> {
    match inv.command_id.as_str() {
        "copy-text" => execute_copy(inv),
        "sha256" => execute_sha256(inv),
        "pack-folder" => execute_pack_folder(inv),
        other => Err(format!("未知命令：{other}")),
    }
}

fn execute_copy(inv: &PluginInvocation) -> Result<PluginResult, String> {
    let suffix = inv
        .parameters
        .as_ref()
        .and_then(|p| p.get("suffix"))
        .and_then(|v| v.as_str())
        .filter(|s| !s.is_empty())
        .unwrap_or("_copy");
    let uppercase = inv
        .parameters
        .as_ref()
        .and_then(|p| p.get("uppercase"))
        .and_then(|v| v.as_bool())
        .unwrap_or(false);

    let mut outputs = Vec::new();
    for (idx, file) in inv.files.iter().enumerate() {
        let name = display_name(file);
        report_progress(&PluginProgress {
            message: format!("正在处理 {name}"),
            percent: Some((idx as f64) * 100.0 / (inv.files.len() as f64)),
            show_in_task_panel: inv.files.len() > 1,
            task_title: None,
        });
        let content = fs::read_to_string(&file.path).map_err(|e| format!("读取失败 {name}: {e}"))?;
        let out_content = if uppercase {
            content.to_uppercase()
        } else {
            content
        };
        let out_dir = format!("/work/{idx}");
        fs::create_dir_all(&out_dir).map_err(|e| e.to_string())?;
        let out_path = format!("{out_dir}/copy.txt");
        fs::write(&out_path, out_content).map_err(|e| e.to_string())?;

        let (stem, ext) = match name.rfind('.') {
            Some(i) if i > 0 => (&name[..i], &name[i..]),
            _ => (name.as_str(), ".txt"),
        };
        outputs.push(PluginOutput {
            path: out_path,
            suggested_name: format!("{stem}{suffix}{ext}"),
            source_path: Some(file.path.clone()),
            subdirectory: None,
        });
    }
    Ok(PluginResult {
        outputs,
        ..Default::default()
    })
}

fn execute_sha256(inv: &PluginInvocation) -> Result<PluginResult, String> {
    let mut items = Vec::new();
    let mut lines = Vec::new();
    for file in &inv.files {
        let name = display_name(file);
        let hex = host::hash_file("sha256", &file.path)?;
        lines.push(format!("{hex}  {name}"));
        items.push(PluginResultItem {
            label: name,
            value: hex,
            copyable: true,
        });
    }
    let summary_text = lines.join("\n");
    Ok(PluginResult {
        clipboard_text: if items.len() == 1 {
            Some(items[0].value.clone())
        } else {
            Some(summary_text.clone())
        },
        notification: Some(format!("已计算 {} 个文件的 SHA-256 并复制到剪贴板", items.len())),
        result_view: Some(PluginResultViewSchema {
            title: "SHA-256 校验结果".to_string(),
            summary: Some("结果已自动复制到剪贴板，可点击单行复制。".to_string()),
            items,
            copy_all_text: Some(summary_text),
            ..Default::default()
        }),
        ..Default::default()
    })
}

fn execute_pack_folder(inv: &PluginInvocation) -> Result<PluginResult, String> {
    let mut outputs = Vec::new();
    for (idx, folder) in inv.files.iter().enumerate() {
        let name = display_name(folder);
        let out_path = format!("/work/{idx}/{name}.zip");
        host::zip_create(&[folder.path.as_str()], &out_path)?;
        outputs.push(PluginOutput {
            path: out_path,
            suggested_name: format!("{name}.zip"),
            source_path: Some(folder.path.clone()),
            subdirectory: None,
        });
    }
    Ok(PluginResult {
        outputs,
        ..Default::default()
    })
}
