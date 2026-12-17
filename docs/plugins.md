# Mac Explorer 插件 SDK 开发指南（API v3 · Wasm）

Mac Explorer 2.0+ 主程序采用 NativeAOT 编译，插件系统全面升级为 **API v3 · WAMR WebAssembly（WASI Preview 1）** 沙盒架构：

- **一次编译，全架构通用**：插件编译为平台无关的 `wasm32-wasip1` 字节码（`.wasm`），同时兼容 Apple Silicon 与 Intel Mac，**无需 Apple 开发者证书签名公证**。
- **双层安全隔离**：运行在内置自签名 Helper（`MacExplorer.PluginWorker`）与 WAMR 无 JIT 解释器沙盒内，官网版与 App Store 版共用完全一致的沙盒引擎。
- **宿主声明式 UI**：插件无需自带任何 GUI 框架，只需返回 JSON 即可由主程序以原生紧凑 macOS 风格渲染表单、交互式双栏面板与结果摘要。
- **原生工具箱（Host API）**：图片/EXIF、2D Skia 画布合成、ZIP、哈希、PDF、文档、音视频、剪贴板、HTTP、隔离 KV 存储与凭证存储由宿主原生提供，大文件零拷贝处理。

---

## 1. 准备环境

- [下载完整 SDK](developers/sdk.html)（最新 `MacExplorer-PluginSDK-2.x.zip`），解压后保留整个目录。
- 安装 **Rust 工具链** 并添加 WASI 目标（也可使用 Go / TinyGo / C / C++ 等任意支持 `wasm32-wasip1` 的语言）：
  ```sh
  rustup target add wasm32-wasip1
  ```
- **免安装 .NET**：SDK 已内置 macOS 全架构 NativeAOT 原生打包校验工具 `tools/mexplug-pack`（同时支持 Apple Silicon 与 Intel Mac），解压即用。
- 使用 **Mac Explorer 2.0.30** 或更新版本安装与调试插件。

SDK 目录结构：

| 目录或文件 | 用途 |
| :--- | :--- |
| `sdk/rust/` | Rust Guest SDK Crate（`macexplorer_plugin_sdk`，含 `export_plugin!` 与全部 Host API 封装） |
| `examples/WasmSimplePlugin/` | 最小 Wasm 示例（声明式表单副本、纯动作 SHA-256 摘要、文件夹打包） |
| `tools/mexplug-pack` | 免 .NET 依赖的 NativeAOT 原生打包校验工具（macOS Universal） |
| `src/SDK/`、`src/PackTool/` | 宿主契约与打包工具源码（供宿主集成或跨平台自行编译） |
| `API.md`、`README.md`、`CHANGELOG.md` | 完整协议说明与版本记录 |

---

## 2. 五分钟跑通第一个 Wasm 插件

在 SDK 解压目录执行：

```sh
cargo build --manifest-path examples/WasmSimplePlugin/Cargo.toml --target wasm32-wasip1 --release
mkdir -p out/WasmSimplePlugin
cp examples/WasmSimplePlugin/target/wasm32-wasip1/release/wasm_simple_plugin.wasm out/WasmSimplePlugin/
cp examples/WasmSimplePlugin/plugin.json out/WasmSimplePlugin/
./tools/mexplug-pack out/WasmSimplePlugin WasmSimplePlugin.mexplug
```

打开 Mac Explorer **「设置 → 插件 → 导入插件 (.mexplug)…」**，选择 `WasmSimplePlugin.mexplug` 确认权限后安装：
- 右键 `.txt` / `.md` → **Wasm 工具示例 → 生成文本副本…**（体验声明式配置表单与文件输出）；
- 右键任意文件 → **Wasm 工具示例 → 计算 SHA-256 校验值**（体验纯动作零输出、自动复制剪贴板与摘要弹窗）；
- 右键任意文件夹 → **Wasm 工具示例 → 打包为 ZIP**（体验文件夹匹配与原生 ZIP 打包）。

---

## 3. 清单格式（`plugin.json` · API v3）

```json
{
  "id": "com.yourcompany.my-plugin",
  "name": "我的插件",
  "version": "1.0.0",
  "apiVersion": 3,
  "runtime": "wasm-wasip1",
  "entry": "my_plugin.wasm",
  "architecture": "wasm32",
  "icon": "document",
  "iconFile": "icon.png",
  "category": "files",
  "summary": "卡片列表展示的一句话核心亮点（最多 240 字）",
  "tags": ["转换", "批处理"],
  "description": "插件详情页展示的完整功能说明",
  "homepage": "https://macexplorer.top/developers/",
  "repository": "https://github.com/yourname/my-plugin",
  "changelog": "1.0.0 首次发布。",
  "developer": "Your Studio",
  "paid": false,
  "trialDays": 0,
  "permissions": [
    "files:read",
    "files:write-output",
    "tools:hash",
    "clipboard"
  ],
  "limits": {
    "maxMemoryMb": 128,
    "maxDataMb": 64
  },
  "settingsSchema": {
    "title": "插件设置",
    "fields": [
      { "id": "apiKey", "type": "password", "label": "API Key", "secret": true }
    ]
  },
  "commands": [
    {
      "id": "run",
      "title": "执行处理…",
      "icon": "document",
      "match": {
        "target": "files",
        "extensions": [".txt", ".md"],
        "minSelection": 1,
        "maxSelection": 100
      }
    }
  ]
}
```

### 关键字段说明
- `apiVersion`：固定为 `3`；`runtime` 固定为 `"wasm-wasip1"`；`architecture` 固定为 `"wasm32"`；`entry` 必须是以 `.wasm` 结尾的有效 WebAssembly 模块。
- `category`：开放平台分类标识，支持 `files`（文件处理）、`media`（图片与音视频）、`document`（文档与 PDF）、`dev`（开发与工具）、`ai`（AI 与自动化）、`network`（网络与同步）、`other`（其他）；缺省时由服务端根据权限自动归类。
- `summary` / `tags` / `homepage` / `repository` / `changelog`：均为可选市场元数据字段；`summary` ≤ 240 字，`tags` 最多 6 项（每项 ≤ 24 字），`homepage` / `repository` 须为有效 `https://` 链接，`changelog` ≤ 4000 字。
- `developer`：仅作本地导入展示参考；上传到 **MacExplorer开放平台** 后由服务端强制绑定账号身份（官方账号统一展示为带认证盾牌的 `MacExplorer社区`）。
- `iconFile`：可选自定义插件图标文件路径（相对路径，如 `"icon.png"`），支持 **PNG / WebP / JPEG** 且文件大小严格 **低于 50 KB**（推荐 `128×128` 或 `256×256` 正方形）。发布到开放平台时会自动提取并托管到 CDN，客户端与网页市场优先展示，未设置时回退内置 `icon` 矢量图标。
- `icon`：内置 Fluent 图标键名，支持 `convert`、`document`、`image`、`pdf`、`table`、`code`、`video`、`audio`、`compress`、`options`、`apps`。
- `match.target`：
  - `"files"`（默认）：匹配本地普通文件；支持 `extensions`、`fileNames`、`textFiles` 或 `"anyFile": true`；
  - `"directories"`：匹配本地文件夹；
  - `"any"`：同时支持文件、文件夹及混合选区。
- `limits`：`maxMemoryMb`（16–512，默认 256）、`maxDataMb`（1–2048，默认 500）。
- `settingsSchema`：可选。声明后在「设置 → 插件」卡片上自动出现「配置」按钮，普通字段保存到 `storage`（键名 `settings:<id>`），`secret: true` 字段保存到隔离凭证存储 `secrets`（键名 `<id>`）。

### 权限列表（`permissions`）
未声明的权限在调用对应 Host API 时会被宿主直接拒绝：

| 权限标识 | 说明 |
| :--- | :--- |
| `files:read` | 读取本次选中的文件或目录（`/in/*`） |
| `files:write-output` | 在 `/work` 中生成新文件并由宿主原子提交到源目录 |
| `files:modify-in-place` | 允许原地修改本次选中的文件（需在 `modifiedPaths` 中声明） |
| `storage` | 插件私有 SQLite KV 存储（按 `pluginId` 隔离，上限 5 MB） |
| `secrets` | 插件私有加密凭证存储（按 `pluginId` 隔离） |
| `clipboard` | 读写系统文本剪贴板 |
| `network` | 通过宿主发起 HTTP/HTTPS 请求（不限域名） |
| `tools:hash` | 原生流式哈希（MD5 / SHA1 / SHA256 / SHA512） |
| `tools:zip` | 原生 ZIP 列表、安全解压与打包 |
| `tools:image` | 原生图像尺寸、转码与 EXIF 元数据读取 |
| `tools:pdf` | 原生 PDF 合并、转图、提文字与压缩 |
| `tools:document` | 原生文档与表格/结构化文本转换 |
| `tools:media` | 原生音视频转码、提音频、GIF 与抽帧 |
| `tools:canvas` | 原生 Skia 2D 声明式画布合成与文字测量 |

---

## 4. 沙盒虚拟目录与 Wasm ABI

### 虚拟路径（WASI Preopens）
- `/in/0/<文件名>`、`/in/1/<文件名>`…：本次选中的文件（APFS 写时复制隔离挂载，绝不暴露同目录其他文件）；若选中文件夹则直接挂载为 `/in/0`、`/in/1`…。
- `/work`：本次调用专属临时输出目录（会话结束自动清理）。`PluginOutput.path` 须指向 `/work/...`。
- `/data`：插件私有持久化目录（按 `pluginId` 隔离，可用于存放下载的模板、字体、缓存封面等）。

### Rust SDK 入口
使用 `macexplorer_plugin_sdk::export_plugin!(handle);` 即可自动导出底层 ABI：

```rust
use macexplorer_plugin_sdk::*;

export_plugin!(handle);

fn handle(action: &str, req_bytes: &[u8]) -> Result<Vec<u8>, String> {
    match action {
        "prepare" => { /* 返回 PluginPreparation（可选 form / panel） */ }
        "execute" => { /* 执行处理并返回 PluginResult */ }
        "ui_action" => { /* 响应交互式面板按钮/搜索/滚动加载并返回最新 PluginPanelSchema */ }
        "check_access" => { /* 付费插件授权与试用检查，返回 PluginAccessResult */ }
        _ => Err(format!("Unsupported action: {action}")),
    }
}
```

### 其他语言（Go / TinyGo / C / C++）底层 ABI
若使用其他语言编译为 `wasm32-wasip1`，只需满足以下极简导出与导入即可接入：
- **Guest 导出**：`memory`、`mep_alloc(i32) -> i32`、`mep_free(i32, i32)`、`mep_invoke(action_ptr, action_len, req_ptr, req_len) -> u64((resp_ptr << 32) | resp_len)`（返回 UTF-8 JSON `{"ok":true,"result":...}` 或 `{"ok":false,"error":"..."}`）。
- **Host 导入（模块 `"macexplorer"`）**：
  - `host_call(op_ptr, op_len, req_ptr, req_len) -> i32`（返回响应字节长度，负值表示错误）
  - `host_read_response(dst_ptr, dst_len) -> i32`
  - `host_progress(json_ptr, json_len)`
  - `host_log(level, msg_ptr, msg_len)`（`0=INFO`, `1=WARN`, `2=ERROR`）

---

## 5. 原生工具箱（Host API 速查）

所有接受路径的参数均使用虚拟路径（`/in/...`、`/work/...`、`/data/...`），大文件在宿主侧零拷贝流式执行：

| 操作名 (`op`) | 核心参数 | 返回示例 |
| :--- | :--- | :--- |
| `hash.file` / `hash.bytes` | `algorithm` (`md5`/`sha1`/`sha256`/`sha512`), `path` 或 `text` / `base64` | `{ "algorithm": "sha256", "hex": "..." }` |
| `zip.list` / `zip.extract` / `zip.create` | `archive` / `destination` / `sources[]`, `output` | `{ "entries": [{ "name", "length", "compressedLength" }] }` / `{ "count": 5, "files": [...] }` / `{ "entries": 5, "bytes": 12345 }` |
| `image.info` / `image.convert` | `path` 或 `input`, `format`, `width`, `height`, `options` | `{ "width": 1920, "height": 1080 }` / `{ "outputPath": "/work/...", "outputFiles": [...], "warnings": [] }` |
| `exif.read` | `path` | `{ "width", "height", "orientation", "make", "model", "lensMake", "lensModel", "focalLength", "focalLength35mm", "fNumber", "exposureTime", "shutterSpeedValue", "exposureBiasValue", "iso", "dateTimeOriginal", "dateTime", "software", "artist", "copyright", "imageDescription" }` |
| `canvas.render` / `canvas.measureText` | `width`, `height`, `backgroundColor`, `format`, `quality`, `output`, `crop`, `layers[]` | `{ "width", "height", "bytes" }` / `{ "width", "height" }` |
| `pdf.fromImages` / `pdf.merge` / `pdf.toImages` / `pdf.toText` / `pdf.compress` | `inputs[]` 或 `input`, `format`, `options` | `{ "outputPath", "outputSubdirectory", "outputFiles", "warnings" }` |
| `document.convert` / `media.convert` | `input`, `format`, `options` | `{ "outputPath", "outputSubdirectory", "outputFiles", "warnings" }` |
| `clipboard.readText` / `clipboard.writeText` | `text` | `{ "text": "..." }` / `{ "ok": true }` |
| `http.request` | `url`, `method`, `headers`, `body` / `bodyBase64`, `contentType`, `responseBase64`, `timeoutSeconds`（1–180，响应上限 20 MB） | `{ "status": 200, "ok": true, "headers": {...}, "body": "..." }`（或 `bodyBase64`） |
| `http.download` | `url`, `output`（虚拟路径）, `headers`, `timeoutSeconds`（1–300） | `{ "status": 200, "bytes": 102400 }` |
| `http.uploadFile` | `url`, `path`（虚拟路径）, `fieldName`（默认 `"file"`）, `method`（默认 `"POST"`）, `fields`（额外表单文本键值）, `headers`, `timeoutSeconds`（1–300） | `{ "status": 200, "ok": true, "body": "..." }` |
| `storage.get` / `set` / `delete` / `listKeys` | `key`, `value`, `prefix` | `{ "value": "..." }` / `{ "keys": [...] }` |
| `secrets.get` / `set` / `delete` | `key`, `value` | `{ "value": "..." }` |
| `fs.stat` / `fs.list` | `path` | `{ "exists": true, "isDirectory": false, "size": 1024 }` / `{ "entries": [{ "name", "isDirectory", "size" }] }` |

### 5.1 2D 画布合成协议（`canvas.render` & `canvas.measureText`）

- 颜色字符串支持 `#RGB`、`#RRGGBB` 或 `#AARRGGBB`（例如 `#80000000` 表示 50% 透明黑色）。
- 阴影对象 `shadow` 通用格式：`{ "dx": 0, "dy": 8, "blur": 16, "color": "#50000000", "only": false }`。
- 画布根字段：
  - `width` / `height`：整数像素，范围 `1–16384`；
  - `backgroundColor`：底色（默认 `#FFFFFFFF`）；
  - `format`：`"jpg"`（默认）、`"png"` 或 `"webp"`；`quality`：`1–100`（默认 `95`）；
  - `output`：输出虚拟路径（如 `"/work/out.png"`）；
  - `crop`（可选）：渲染后裁切区域 `{ "x": 0, "y": 0, "width": 500, "height": 500 }`；
  - `layers[]`：按从底到顶顺序绘制，任意图层均支持可选 `clipRect: { "x", "y", "width", "height" }`。
- 六种图层类型字段：
  1. **`rect`**：`x`, `y`, `width`, `height`, `cornerRadius`, `opacity`（0–1）, `color`（填充色）, `strokeColor`, `strokeWidth`, `shadow`。
  2. **`gradient`**：`x`, `y`, `width`, `height`, `startColor`, `endColor`, `direction`（`"vertical"` 默认 | `"horizontal"`）, `cornerRadius`。
  3. **`image`**：`path`（虚拟路径，自动校正 EXIF 旋转方向）, `x`, `y`, `width`, `height`, `fit`（`"contain"` 默认 | `"cover"` | `"fill"`）, `cornerRadius`, `blurRadius`, `opacity`, `whiteToTransparent`（布尔，纯白像素转透明）, `shadow`。
  4. **`svg`**：`path`（虚拟路径）或 `svgText`（内联 SVG 字符串）, `x`, `y`, `width`, `height`, `tintColor`（可选统一着色）。
  5. **`text`**：
     - 单段模式：`text`, `x`, `y`, `align`（`"left"` 默认 | `"center"` | `"right"`）, `fontSize`（默认 `24`）, `fontFamily`（默认回退 `PingFang SC` / `Helvetica Neue`）, `fontPath`（自定义字体虚拟路径，如 `"/data/font.ttf"`）, `fontWeight`（`"regular"` | `"light"` | `"medium"` | `"semibold"` | `"bold"`）, `italic`, `color`, `opacity`, `letterSpacing`, `maxWidth`（超宽自动缩小字号）, `baseline`（默认 `false`，`y` 为顶部坐标）, `shadow`。
     - 富文本换行模式：使用 `spans: [{ "text", "fontSize?", "fontFamily?", "fontPath?", "fontWeight?", "italic?", "color?" }]`，配合 `wrapWidth` 自动折行（支持 `\n` 换行）。
  6. **`line`**：`x1`, `y1`, `x2`, `y2`, `strokeWidth`, `color`。
- **`canvas.measureText`**：传入与 `text` 图层一致的字体/字号/`text`（或 `spans` + `wrapWidth`）参数，返回 `{ "width": 120.5, "height": 28.0 }`。

### 5.2 文件转换与媒体参数（`image.convert` / `pdf.*` / `document.convert` / `media.convert`）

单输入操作传入 `{ "input": "/in/0/a.png", "format": "Webp", "width": 1280, "height": 720, "workSubdir": "step1", "options": { ... } }`；多输入操作（`pdf.fromImages` / `pdf.merge`）传入 `{ "inputs": ["/in/0/1.png", "/in/1/2.png"], "options": { ... } }`。

| 类别 | 对应 `op` | 合法 `format` 枚举字符串（忽略大小写） | 常用 `options` 字段 |
| :--- | :--- | :--- | :--- |
| 图片 | `image.convert` | `Png`, `Jpg`, `Webp`, `Heic`, `Tiff`, `Ico`, `Icns` | `quality`（1–100）, `resizeMode`（`"original"` \| `"scale"` \| `"max-edge"`）, `scalePercent`（10–200）, `maxEdge`（64–8192）, `stripMetadata`（布尔） |
| PDF | `pdf.fromImages` / `pdf.merge` / `pdf.toImages` / `pdf.toText` / `pdf.compress` | `ImagesToPdf`, `PdfMerge`, `PdfCompress`, `PdfToPng`, `PdfToJpg`, `PdfToTxt`, `PdfToMarkdown` | `pdfPageLayout`（`"fit-image"` \| `"a4"`）, `pdfCompressionLevel`（`"light"` \| `"balanced"` \| `"small"`）, `pageRange`（如 `"1-3,5"`）, `pdfDpi`, `enableOcr`（布尔）, `orderedSourcePaths` |
| 文档与表格 | `document.convert` | `Docx`, `Pdf`, `Html`, `Markdown`, `Txt`, `Xlsx`, `Csv`, `Tsv`, `Json`, `Yaml`, `Xml`, `Utf8` | `exportAllSheets`（布尔）, `normalizeLineEndings`（布尔） |
| 音视频 | `media.convert` | `Mp4`, `M4a`, `Wav`, `Gif`, `VideoFramePng` | `videoPreset`（`"high"` \| `"balanced"` \| `"small"`）, `videoCodec`（`"h264"` \| `"hevc"`）, `gifFps`, `gifMaxWidth`, `gifMaxSeconds`, `audioBitrateKbps` |

> 返回对象包含 `outputPath`（主输出虚拟路径）、`outputFiles[]`（多文件输出时包含 `{ path, suggestedName, subdirectory }`）与 `warnings[]`。

### 5.3 Rust SDK（`macexplorer_plugin_sdk` 3.1+）便捷封装

- `host::*` 完整覆盖全部 Host API：`hash_file` / `hash_bytes` / `hash_bytes_base64`、`zip_list` / `zip_extract` / `zip_create`、`image_info` / `image_info_typed` / `image_convert`、`exif_read` / `exif_read_typed`、`canvas_render` / `canvas_measure_text`、`pdf_op` / `document_op` / `media_convert`、`clipboard_read_text` / `clipboard_write_text`、`http_request` / `http_download` / `http_upload_file`、`storage_get` / `storage_set` / `storage_delete` / `storage_list_keys` / `setting_get`、`secret_get` / `secret_set` / `secret_delete`、`fs_stat` / `fs_list`。
- 常用辅助方法：`file.display_name()`、`file.effective_path()`、`inv.param_str/bool/i64/f64(key)`、`req.payload_str/i64(key)`、`req.form_str/bool(key)`。
- 在非 `wasm32` 目标上内置安全空桩，可直接在 macOS 本机执行 `cargo test` 测试纯业务与序列化逻辑。

---

## 6. 宿主声明式 UI

1. **紧凑配置表单（`PluginPreparation.form`）**：支持 `text`、`password`、`multiline`、`number`（支持 `aspectRatioGroup` 联动宽高）、`toggle`、`select`、`segmented`、`checkbox`、`note`，可通过 `sections` 分组，用户提交后值自动写入 `invocation.parameters`。
2. **交互式双栏面板（`PluginPreparation.panel`）**：适合模板库、在线素材市场、分步预览等复杂交互场景；支持 `headerActions`（融入窗口标题栏）、`leftPane`/`rightPane` 卡片列表与封面缩略图、搜索框、**滚动到底部自动触发 `footerAction` 加载下一页**、以及 `formModal` 嵌套登录表单；完成时返回 `completed: true` 与 `result`。
3. **纯动作与结果摘要（`PluginResult`）**：`outputs` 允许为空数组 `[]`；可单独返回 `clipboardText`、`notification`、`modifiedPaths` 或 `resultView`（展示可复制的键值摘要弹窗）。

---

## 7. 账号、付费与试用

清单声明 `"paid": true` 与 `"trialDays": 7` 时，宿主在点击命令前调用 `check_access`（传入宿主维护的防篡改 `PluginTrial`）：
- 返回 `status` 字符串枚举：`Allowed`、`TrialAvailable`、`TrialExpired`、`LoginRequired`、`PurchaseRequired`、`Failed`。
- 登录表单与账号管理通过 `PluginFormSchema` / `PluginPanelSchema.formModal` 完成，凭证保存在 `secrets` 中。
- 官网版支持内置插件市场搜索、一键安装、更新与付费试用；App Store 版共用同一套 WAMR 引擎并支持本地 `.mexplug` 导入。

---

## 8. 打包、验证与发布

```sh
./tools/mexplug-pack <构建输出目录> <插件名.mexplug>
```

> 若通过浏览器下载 SDK ZIP 后首次运行被 macOS 拦截，执行 `xattr -dr com.apple.quarantine tools/mexplug-pack` 即可放行。

打包工具会自动执行以下安全拦截：
- 拒绝路径越界、符号链接、重复文件与覆盖已有输出；
- 校验 `plugin.json`、`.wasm` 魔数（`\0asm`）以及可选自定义图标 `iconFile`（PNG/WebP/JPEG 魔数且严格小于 50 KB）；
- **强制拒绝包含任何原生 Mach-O 二进制**；
- 打包成功后打印完整 SHA-256 校验值。

发布流程：
1. 打开 [MacExplorer开放平台 · 开发者中心](developers/console.html) 登录账号；
2. 拖入 `.mexplug`，核对清单预览（ID、版本、分类、运行时、权限与命令）；
3. 上传并等待后端校验通过后自动上架，官网版用户可在客户端「设置 → 插件 → 发现」一键安装，所有用户也可在 [MacExplorer开放平台 · 插件市场](developers/index.html) 直接下载 `.mexplug` 到本地导入。

## 许可

SDK、示例与打包工具采用 MIT 许可；主程序内嵌的 WAMR 运行时采用 Apache-2.0 WITH LLVM-exception。
