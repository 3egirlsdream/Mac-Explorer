use macexplorer_plugin_sdk::*;
use serde_json::{json, Map, Value};
use std::collections::HashSet;

export_plugin!(handle);

fn handle(action: &str, req_bytes: &[u8]) -> Result<Vec<u8>, String> {
    match action {
        "prepare" => {
            let invocation: PluginInvocation =
                serde_json::from_slice(req_bytes).map_err(|e| format!("Invalid invocation: {e}"))?;
            let prep = prepare(&invocation)?;
            serde_json::to_vec(&prep).map_err(|e| e.to_string())
        }
        "execute" => {
            let invocation: PluginInvocation =
                serde_json::from_slice(req_bytes).map_err(|e| format!("Invalid invocation: {e}"))?;
            let res = execute(&invocation)?;
            serde_json::to_vec(&res).map_err(|e| e.to_string())
        }
        _ => Err(format!("Unsupported action: {action}")),
    }
}

fn file_name(file: &PluginFile) -> String {
    if let Some(ref name) = file.file_name {
        if !name.is_empty() {
            return name.clone();
        }
    }
    file.path
        .rsplit('/')
        .next()
        .unwrap_or(&file.path)
        .to_string()
}

fn file_stem(name: &str) -> String {
    match name.rfind('.') {
        Some(idx) if idx > 0 => name[..idx].to_string(),
        _ => name.to_string(),
    }
}

fn file_ext_lower(name: &str) -> String {
    match name.rfind('.') {
        Some(idx) if idx > 0 => name[idx..].to_ascii_lowercase(),
        _ => String::new(),
    }
}

fn is_image_ext(ext: &str) -> bool {
    matches!(
        ext,
        ".png"
            | ".jpg"
            | ".jpeg"
            | ".heic"
            | ".heif"
            | ".webp"
            | ".tif"
            | ".tiff"
            | ".bmp"
            | ".gif"
            | ".svg"
            | ".ico"
            | ".icns"
            | ".dng"
            | ".cr2"
            | ".cr3"
            | ".nef"
            | ".arw"
            | ".raf"
            | ".orf"
            | ".rw2"
            | ".pef"
            | ".srw"
            | ".rwl"
    )
}

fn is_video_ext(ext: &str) -> bool {
    matches!(ext, ".mov" | ".mp4" | ".m4v")
}

fn is_audio_ext(ext: &str) -> bool {
    matches!(
        ext,
        ".wav" | ".aiff" | ".aif" | ".caf" | ".flac" | ".mp3" | ".m4a" | ".aac"
    )
}

fn is_rich_doc_ext(ext: &str) -> bool {
    matches!(ext, ".rtf" | ".odt" | ".html" | ".htm" | ".webarchive")
}

fn category_for_name(name: &str) -> &'static str {
    let ext = file_ext_lower(name);
    if is_image_ext(&ext) {
        "image"
    } else if ext == ".pdf" {
        "pdf"
    } else if is_video_ext(&ext) {
        "video"
    } else if is_audio_ext(&ext) {
        "audio"
    } else if matches!(ext.as_str(), ".xlsx" | ".csv" | ".tsv") {
        "spreadsheet"
    } else if matches!(ext.as_str(), ".json" | ".yaml" | ".yml" | ".xml") {
        "structured"
    } else if ext == ".doc" || ext == ".docx" || is_rich_doc_ext(&ext) {
        "document"
    } else {
        "text"
    }
}

fn available_formats_for_name(name: &str) -> Vec<&'static str> {
    let ext = file_ext_lower(name);
    if is_image_ext(&ext) {
        vec![
            "Png",
            "Jpg",
            "Webp",
            "Heic",
            "Tiff",
            "Ico",
            "Icns",
            "ImagesToPdf",
        ]
    } else if ext == ".pdf" {
        vec![
            "PdfToPng",
            "PdfToJpg",
            "PdfToTxt",
            "PdfToMarkdown",
            "PdfCompress",
            "PdfMerge",
        ]
    } else if is_video_ext(&ext) {
        vec!["Mp4", "M4a", "Wav", "Gif", "VideoFramePng"]
    } else if is_audio_ext(&ext) {
        vec!["M4a", "Wav"]
    } else if ext == ".xlsx" {
        vec!["Csv", "Tsv", "Json"]
    } else if matches!(ext.as_str(), ".csv" | ".tsv") {
        vec!["Xlsx", "Json", "Csv", "Tsv", "Docx", "Pdf", "Utf8"]
    } else if ext == ".json" {
        vec!["Yaml", "Xml", "Docx", "Pdf", "Utf8"]
    } else if matches!(ext.as_str(), ".yaml" | ".yml") {
        vec!["Json", "Xml", "Docx", "Pdf", "Utf8"]
    } else if ext == ".xml" {
        vec!["Json", "Yaml", "Docx", "Pdf", "Utf8"]
    } else if ext == ".docx" {
        vec!["Pdf", "Markdown", "Txt"]
    } else if ext == ".doc" || is_rich_doc_ext(&ext) {
        vec!["Pdf", "Docx", "Txt"]
    } else if matches!(ext.as_str(), ".md" | ".markdown") {
        vec!["Docx", "Pdf", "Html", "Utf8"]
    } else {
        vec!["Docx", "Pdf", "Utf8"]
    }
}

fn try_fixed_format(command_id: &str) -> Option<&'static str> {
    match command_id {
        "to-docx" => Some("Docx"),
        "to-pdf" => Some("Pdf"),
        "to-png" => Some("Png"),
        "to-jpg" => Some("Jpg"),
        "to-webp" => Some("Webp"),
        "to-heic" => Some("Heic"),
        "images-to-pdf" => Some("ImagesToPdf"),
        "merge-pdf" => Some("PdfMerge"),
        "pdf-to-png" => Some("PdfToPng"),
        "pdf-to-txt" => Some("PdfToTxt"),
        "compress-pdf" => Some("PdfCompress"),
        "to-md" => Some("Markdown"),
        "to-html" => Some("Html"),
        "to-csv" => Some("Csv"),
        "to-xlsx" => Some("Xlsx"),
        "to-json" => Some("Json"),
        "to-yaml" => Some("Yaml"),
        "to-xml" => Some("Xml"),
        "to-utf8" => Some("Utf8"),
        "to-mp4" => Some("Mp4"),
        "extract-audio" => Some("M4a"),
        "to-gif" => Some("Gif"),
        "to-m4a" => Some("M4a"),
        "to-wav" => Some("Wav"),
        _ => None,
    }
}

fn normalize_format_name(raw: &str) -> Option<&'static str> {
    match raw.to_ascii_lowercase().as_str() {
        "docx" => Some("Docx"),
        "pdf" => Some("Pdf"),
        "png" => Some("Png"),
        "jpg" | "jpeg" => Some("Jpg"),
        "webp" => Some("Webp"),
        "heic" => Some("Heic"),
        "tiff" | "tif" => Some("Tiff"),
        "ico" => Some("Ico"),
        "icns" => Some("Icns"),
        "imagestopdf" => Some("ImagesToPdf"),
        "pdfmerge" => Some("PdfMerge"),
        "pdfcompress" => Some("PdfCompress"),
        "pdftopng" => Some("PdfToPng"),
        "pdftojpg" => Some("PdfToJpg"),
        "pdftotxt" => Some("PdfToTxt"),
        "pdftomarkdown" => Some("PdfToMarkdown"),
        "html" => Some("Html"),
        "markdown" | "md" => Some("Markdown"),
        "txt" => Some("Txt"),
        "xlsx" => Some("Xlsx"),
        "csv" => Some("Csv"),
        "tsv" => Some("Tsv"),
        "json" => Some("Json"),
        "yaml" | "yml" => Some("Yaml"),
        "xml" => Some("Xml"),
        "utf8" => Some("Utf8"),
        "mp4" => Some("Mp4"),
        "m4a" => Some("M4a"),
        "wav" => Some("Wav"),
        "gif" => Some("Gif"),
        "videoframepng" => Some("VideoFramePng"),
        _ => None,
    }
}

fn output_extension(format: &str) -> &'static str {
    match format {
        "Docx" => "docx",
        "Pdf" | "ImagesToPdf" | "PdfMerge" | "PdfCompress" => "pdf",
        "Png" | "PdfToPng" | "VideoFramePng" => "png",
        "Jpg" | "PdfToJpg" => "jpg",
        "Webp" => "webp",
        "Heic" => "heic",
        "Tiff" => "tiff",
        "Ico" => "ico",
        "Icns" => "icns",
        "Html" => "html",
        "Markdown" | "PdfToMarkdown" => "md",
        "Txt" | "PdfToTxt" | "Utf8" => "txt",
        "Xlsx" => "xlsx",
        "Csv" => "csv",
        "Tsv" => "tsv",
        "Json" => "json",
        "Yaml" => "yaml",
        "Xml" => "xml",
        "Mp4" => "mp4",
        "M4a" => "m4a",
        "Wav" => "wav",
        "Gif" => "gif",
        _ => "bin",
    }
}

fn host_op_for_format(format: &str) -> &'static str {
    match format {
        "Png" | "Jpg" | "Webp" | "Heic" | "Tiff" | "Ico" | "Icns" => "image.convert",
        "ImagesToPdf" => "pdf.fromImages",
        "PdfMerge" => "pdf.merge",
        "PdfToPng" | "PdfToJpg" => "pdf.toImages",
        "PdfToTxt" | "PdfToMarkdown" => "pdf.toText",
        "PdfCompress" => "pdf.compress",
        "Mp4" | "M4a" | "Wav" | "Gif" | "VideoFramePng" => "media.convert",
        _ => "document.convert",
    }
}

fn is_media_format(format: &str) -> bool {
    matches!(format, "Mp4" | "M4a" | "Wav" | "Gif" | "VideoFramePng")
}

fn loc(culture: &str, zh: &'static str, en: &'static str, fr: &'static str, zht: &'static str) -> &'static str {
    let c = culture.to_ascii_lowercase();
    if c.starts_with("en") {
        en
    } else if c.starts_with("fr") {
        fr
    } else if c.starts_with("zh-hant") || c == "zh-tw" || c == "zh-hk" || c == "zh-mo" {
        zht
    } else {
        zh
    }
}

fn validate_files(invocation: &PluginInvocation) -> Result<(), String> {
    if invocation.files.is_empty() {
        return Err(loc(
            &invocation.culture,
            "请至少选择一个本地文件。",
            "Select at least one local file.",
            "Sélectionnez au moins un fichier local.",
            "請至少選擇一個本機檔案。",
        )
        .to_string());
    }
    for file in &invocation.files {
        if file.source != "local" || file.is_directory {
            return Err(loc(
                &invocation.culture,
                "文件转换仅支持本地文件。",
                "File conversion only supports local files.",
                "La conversion de fichiers ne prend en charge que les fichiers locaux.",
                "檔案轉換僅支援本機檔案。",
            )
            .to_string());
        }
    }
    Ok(())
}

fn resolve_format(invocation: &PluginInvocation) -> Result<&'static str, String> {
    if invocation.command_id == "configure" {
        if let Some(ref params) = invocation.parameters {
            if let Some(raw) = params.get("targetFormat").and_then(|v| v.as_str()) {
                if let Some(fmt) = normalize_format_name(raw) {
                    return Ok(fmt);
                }
            }
        }
        return Err(loc(
            &invocation.culture,
            "未知的转换命令。",
            "Unknown conversion command.",
            "Commande de conversion inconnue.",
            "未知的轉換命令。",
        )
        .to_string());
    }
    try_fixed_format(&invocation.command_id).ok_or_else(|| {
        loc(
            &invocation.culture,
            "未知的转换命令。",
            "Unknown conversion command.",
            "Commande de conversion inconnue.",
            "未知的轉換命令。",
        )
        .to_string()
    })
}

fn validate_for_format(invocation: &PluginInvocation, format: &str) -> Result<(), String> {
    validate_files(invocation)?;
    if format == "PdfMerge" && invocation.files.len() < 2 {
        return Err(loc(
            &invocation.culture,
            "合并 PDF 至少需要两个 PDF 文件。",
            "Merging PDF requires at least two PDF files.",
            "La fusion de PDF nécessite au moins deux fichiers PDF.",
            "合併 PDF 至少需要兩個 PDF 檔案。",
        )
        .to_string());
    }
    for file in &invocation.files {
        let name = file_name(file);
        let available = available_formats_for_name(&name);
        if !available.contains(&format) {
            let tpl = loc(
                &invocation.culture,
                "此文件不支持所选转换格式：",
                "This file does not support the selected format: ",
                "Ce fichier ne prend pas en charge le format sélectionné : ",
                "此檔案不支援所選轉換格式：",
            );
            return Err(format!("{tpl}{name}"));
        }
    }
    Ok(())
}

fn intersect_available_formats(files: &[PluginFile]) -> Vec<&'static str> {
    if files.is_empty() {
        return vec![];
    }
    let mut common = available_formats_for_name(&file_name(&files[0]));
    for file in &files[1..] {
        let next: HashSet<&'static str> = available_formats_for_name(&file_name(file)).into_iter().collect();
        common.retain(|f| next.contains(f));
    }
    if files.len() < 2 {
        common.retain(|f| *f != "PdfMerge");
    }
    common
}

fn pick_default_format(files: &[PluginFile], common: &[&'static str], category: &str) -> &'static str {
    if category == "pdf" && files.len() > 1 && common.contains(&"PdfMerge") {
        return "PdfMerge";
    }
    let ext = file_ext_lower(&file_name(&files[0]));
    let preferred = match category {
        "image" => {
            if ext == ".jpg" || ext == ".jpeg" {
                "Png"
            } else {
                "Jpg"
            }
        }
        "pdf" => "PdfToPng",
        "video" => {
            if ext == ".mp4" {
                "M4a"
            } else {
                "Mp4"
            }
        }
        "audio" => {
            if ext == ".m4a" {
                "Wav"
            } else {
                "M4a"
            }
        }
        "spreadsheet" => {
            if ext == ".xlsx" {
                "Csv"
            } else {
                "Xlsx"
            }
        }
        "structured" => {
            if ext == ".json" {
                "Yaml"
            } else {
                "Json"
            }
        }
        _ => "Pdf",
    };
    if common.contains(&preferred) {
        preferred
    } else {
        common[0]
    }
}

fn prepare(invocation: &PluginInvocation) -> Result<PluginPreparation, String> {
    validate_files(invocation)?;

    if invocation.command_id == "configure" {
        let common = intersect_available_formats(&invocation.files);
        if common.is_empty() {
            let name = file_name(&invocation.files[0]);
            return Err(format!("此文件不支持所选转换格式：{name}"));
        }
        let category = category_for_name(&file_name(&invocation.files[0]));
        let default_format = pick_default_format(&invocation.files, &common, category);
        let (mut img_w, mut img_h) = (None, None);
        if category == "image" && invocation.files.len() == 1 {
            if let Ok(info) = host::image_info(&invocation.files[0].path) {
                img_w = info.get("width").and_then(|v| v.as_i64()).map(|n| n as i32);
                img_h = info.get("height").and_then(|v| v.as_i64()).map(|n| n as i32);
            }
        }
        let file_names: Vec<String> = invocation.files.iter().map(file_name).collect();
        let file_paths: Vec<String> = invocation.files.iter().map(|f| f.path.clone()).collect();
        let can_reorder = invocation.files.len() > 1 && (category == "image" || category == "pdf");
        let default_subfolder = matches!(default_format, "PdfToPng" | "PdfToJpg");

        let payload = json!({
            "category": category,
            "availableFormats": common,
            "defaultFormat": default_format,
            "fileNames": file_names,
            "filePaths": file_paths,
            "imageWidth": img_w,
            "imageHeight": img_h,
            "canReorder": can_reorder,
            "defaultSubfolder": default_subfolder
        });

        let title = loc(&invocation.culture, "文件转换", "File Conversion", "Conversion de fichiers", "檔案轉換");
        return Ok(PluginPreparation {
            configuration: Some(PluginConfiguration {
                kind: "conversion-options".to_string(),
                title: title.to_string(),
                width: img_w.unwrap_or(0),
                height: img_h.unwrap_or(0),
                format: default_format.to_string(),
                options: Some(payload),
            }),
            form: None,
            panel: None,
            surface: None,
            surface_v2: None,
        });
    }

    let format = resolve_format(invocation)?;
    validate_for_format(invocation, format)?;

    if (format == "Png" || format == "Jpg") && invocation.files.len() == 1 {
        let ext = file_ext_lower(&file_name(&invocation.files[0]));
        if matches!(ext.as_str(), ".svg" | ".ico" | ".icns" | ".webp") {
            let info = host::image_info(&invocation.files[0].path)?;
            let w = info.get("width").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            let h = info.get("height").and_then(|v| v.as_i64()).unwrap_or(0) as i32;
            let fmt_upper = format.to_ascii_uppercase();
            let title_prefix = loc(&invocation.culture, "转为 ", "Convert to ", "Convertir en ", "轉為 ");
            return Ok(PluginPreparation {
                configuration: Some(PluginConfiguration {
                    kind: "image-size".to_string(),
                    title: format!("{title_prefix}{fmt_upper}"),
                    width: w,
                    height: h,
                    format: format.to_string(),
                    options: None,
                }),
                form: None,
                panel: None,
                surface: None,
                surface_v2: None,
            });
        }
    }

    Ok(PluginPreparation::default())
}

fn extract_options_object(invocation: &PluginInvocation) -> (Option<(i32, i32)>, Option<Value>) {
    let Some(ref params) = invocation.parameters else {
        return (None, None);
    };
    if params.is_empty() {
        return (None, None);
    }
    let explicit_size = match (
        params.get("width").and_then(|v| v.as_i64()),
        params.get("height").and_then(|v| v.as_i64()),
    ) {
        (Some(w), Some(h)) => Some((w as i32, h as i32)),
        _ => None,
    };
    let mut map = Map::new();
    for (k, v) in params {
        map.insert(k.clone(), v.clone());
    }
    if !map.contains_key("enableOcr") {
        map.insert("enableOcr".to_string(), Value::Bool(true));
    }
    if !map.contains_key("normalizeLineEndings") {
        map.insert("normalizeLineEndings".to_string(), Value::Bool(true));
    }
    (explicit_size, Some(Value::Object(map)))
}

fn suggested_file_name(culture: &str, name: &str, format: &str, ext: &str) -> String {
    let stem = file_stem(name);
    if format == "Utf8" {
        let src_ext = file_ext_lower(name);
        if src_ext.is_empty() {
            return format!("{stem}_utf8.txt");
        }
        return format!("{stem}_utf8{src_ext}");
    }
    if format == "PdfCompress" {
        let tag = loc(culture, "压缩", "compressed", "compresse", "壓縮");
        return format!("{stem}_{tag}.pdf");
    }
    if format == "VideoFramePng" {
        let tag = loc(culture, "封面", "frame", "image", "封面");
        return format!("{stem}_{tag}.png");
    }
    format!("{stem}.{ext}")
}

fn execute(invocation: &PluginInvocation) -> Result<PluginResult, String> {
    let format = resolve_format(invocation)?;
    validate_for_format(invocation, format)?;

    let (explicit_size, options_val) = extract_options_object(invocation);
    let output_to_subfolder = options_val
        .as_ref()
        .and_then(|o| o.get("outputToSubfolder"))
        .and_then(|v| v.as_bool())
        .unwrap_or(false);

    let is_multi_merge = matches!(format, "PdfMerge" | "ImagesToPdf");
    let show_in_task_panel = invocation.files.len() > 1
        || is_media_format(format)
        || matches!(
            format,
            "PdfToPng" | "PdfToJpg" | "PdfCompress" | "PdfToTxt" | "PdfToMarkdown" | "PdfMerge" | "ImagesToPdf"
        );

    if is_multi_merge {
        let sources: Vec<_> = invocation.files.iter().map(|f| f.path.as_str()).collect();
        let mut options = options_val;
        // Forward the validated order once, never the original unchecked option.
        let order = options
            .as_mut()
            .and_then(Value::as_object_mut)
            .and_then(|o| o.remove("orderedSourcePaths"));
        let ordered_paths = order
            .as_ref()
            .and_then(Value::as_array)
            .filter(|arr| arr.len() == sources.len())
            .and_then(|arr| {
                let mut remaining: HashSet<_> = sources.iter().copied().collect();
                arr.iter()
                    .map(|v| v.as_str().filter(|p| remaining.remove(*p)))
                    .collect::<Option<Vec<_>>>()
            })
            .unwrap_or(sources);

        let anchor_path = ordered_paths[0];
        let anchor_file = invocation
            .files
            .iter()
            .find(|f| f.path == anchor_path)
            .unwrap_or(&invocation.files[0]);
        let anchor_file_name = file_name(anchor_file);
        let anchor_stem = file_stem(&anchor_file_name);

        let proc_prefix = loc(&invocation.culture, "正在转换 ", "Converting ", "Conversion de ", "正在轉換 ");
        report_progress(&PluginProgress {
            message: format!("{proc_prefix}{anchor_file_name}"),
            percent: Some(0.0),
            show_in_task_panel,
            task_title: None,
        });

        let op = host_op_for_format(format);
        let mut req = json!({
            "inputs": ordered_paths,
            "format": format,
            "workSubdir": "merged",
            "culture": invocation.culture
        });
        if let Some(opts) = options {
            req["options"] = opts;
        }
        let res = call_host(op, &req)?;
        let out_path = res
            .get("outputPath")
            .and_then(|v| v.as_str())
            .ok_or_else(|| "Conversion host did not return outputPath".to_string())?
            .to_string();
        let warnings: Vec<String> = res
            .get("warnings")
            .and_then(|v| v.as_array())
            .map(|a| a.iter().filter_map(|x| x.as_str().map(|s| s.to_string())).collect())
            .unwrap_or_default();

        let suggested = if invocation.files.len() > 1 {
            let merged_tag = loc(&invocation.culture, "合并", "merged", "fusionne", "合併");
            format!("{anchor_stem}_{merged_tag}.pdf")
        } else {
            format!("{anchor_stem}.pdf")
        };
        let sub_dir = if output_to_subfolder {
            Some(format!("{anchor_stem}_PDF"))
        } else {
            None
        };

        report_progress(&PluginProgress {
            message: format!("{proc_prefix}{anchor_file_name}"),
            percent: Some(100.0),
            show_in_task_panel,
            task_title: None,
        });

        return Ok(PluginResult {
            outputs: vec![PluginOutput {
                path: out_path,
                suggested_name: suggested,
                source_path: Some(anchor_path.to_owned()),
                subdirectory: sub_dir,
            }],
            warnings,
            ..Default::default()
        });
    }

    let ext = output_extension(format);
    let batch = invocation.files.len() > 1;
    let batch_sub_dir = if output_to_subfolder && batch {
        let tag = loc(&invocation.culture, "转换结果", "Converted", "Convertis", "轉換結果");
        Some(format!("{tag}_{}", ext.to_ascii_uppercase()))
    } else {
        None
    };

    let mut outputs = Vec::new();
    let mut warnings = Vec::new();
    let mut seen_warnings = HashSet::new();
    let op = host_op_for_format(format);
    let proc_prefix = loc(&invocation.culture, "正在转换 ", "Converting ", "Conversion de ", "正在轉換 ");

    for (index, file) in invocation.files.iter().enumerate() {
        let name = file_name(file);
        let pct = (index as f64) * 100.0 / (invocation.files.len() as f64);
        let label = if batch {
            format!("{proc_prefix}{name}（{}/{}）", index + 1, invocation.files.len())
        } else {
            format!("{proc_prefix}{name}")
        };
        report_progress(&PluginProgress {
            message: label,
            percent: Some(pct),
            show_in_task_panel,
            task_title: None,
        });

        let mut req = json!({
            "input": file.path,
            "format": format,
            "workSubdir": index.to_string(),
            "culture": invocation.culture
        });
        if let Some((w, h)) = explicit_size {
            req["width"] = json!(w);
            req["height"] = json!(h);
        }
        if let Some(ref opts) = options_val {
            req["options"] = opts.clone();
        }

        let res = call_host(op, &req)?;

        if let Some(multi) = res.get("outputFiles").and_then(|v| v.as_array()).filter(|a| !a.is_empty()) {
            for item in multi {
                if let (Some(p), Some(s)) = (
                    item.get("path").and_then(|v| v.as_str()),
                    item.get("suggestedName").and_then(|v| v.as_str()),
                ) {
                    let item_sub = item
                        .get("subdirectory")
                        .and_then(|v| v.as_str())
                        .map(|x| x.to_string())
                        .or_else(|| batch_sub_dir.clone());
                    outputs.push(PluginOutput {
                        path: p.to_string(),
                        suggested_name: s.to_string(),
                        source_path: Some(file.path.clone()),
                        subdirectory: item_sub,
                    });
                }
            }
        } else if let Some(out_path) = res.get("outputPath").and_then(|v| v.as_str()) {
            let suggested = suggested_file_name(&invocation.culture, &name, format, ext);
            let res_sub = res
                .get("outputSubdirectory")
                .and_then(|v| v.as_str())
                .map(|x| x.to_string());
            let sub_dir = res_sub.or_else(|| batch_sub_dir.clone()).or_else(|| {
                if output_to_subfolder {
                    Some(format!("{}_{}", file_stem(&name), ext.to_ascii_uppercase()))
                } else {
                    None
                }
            });
            outputs.push(PluginOutput {
                path: out_path.to_string(),
                suggested_name: suggested,
                source_path: Some(file.path.clone()),
                subdirectory: sub_dir,
            });
        }

        if let Some(arr) = res.get("warnings").and_then(|v| v.as_array()) {
            for w in arr.iter().filter_map(|x| x.as_str()) {
                if seen_warnings.insert(w.to_string()) {
                    warnings.push(w.to_string());
                }
            }
        }
    }

    Ok(PluginResult {
        outputs,
        warnings,
        ..Default::default()
    })
}
