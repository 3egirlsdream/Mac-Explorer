# Mac Explorer 插件 SDK 开发指南（API v3 / v4 · A2UI v2 · Wasm）

Mac Explorer 2.0+ 主程序采用 NativeAOT 编译，插件系统基于 **WAMR WebAssembly（WASI Preview 1）** 沙盒架构，当前支持 **API v3**（基础沙盒与 A2UI v1）与 **API v4**（A2UI v2.1 响应式界面引擎）：

- **一次编译，全架构通用**：插件编译为平台无关的 `wasm32-wasip1` 字节码（`.wasm`），同时兼容 Apple Silicon / Intel Mac 与 Windows `x64` / `arm64`（`MExplorer`），**无需 Apple 开发者证书签名公证**。
- **双层安全隔离**：运行在内置自签名 Helper（`MacExplorer.PluginWorker`）与 WAMR 无 JIT 解释器沙盒内，官网版与 App Store 版共用完全一致的沙盒引擎。
- **宿主声明式 UI（A2UI v2）**：内置 **47** 种原生 Avalonia 组件、作用域模板循环（`repeat`）、安全表达式（14 个纯函数）、零 IPC 本地动作（`localOn`）、增量补丁（`patchNodes`）与实时 Skia `canvas` 预览。
- **原生工具箱（Host API）**：图片/EXIF、2D Skia 画布合成、ZIP、哈希、PDF、文档、音视频、剪贴板、HTTP、隔离 KV 存储与凭证存储由宿主原生提供，大文件零拷贝处理。

---

## 1. 准备环境

- [下载完整 SDK](https://macexplorer.top/developers/sdk)（最新 `MacExplorer-PluginSDK-3.3.0.zip`），解压后保留整个目录。
- **官方示例仓库**：所有示例插件已统一维护在 [github.com/3egirlsdream/Mac-Explorer-Plugins](https://github.com/3egirlsdream/Mac-Explorer-Plugins)（不再打包进 SDK 压缩包）。
- 安装 **Rust 工具链** 并添加 WASI 目标（也可使用 Go / TinyGo / C / C++ 等任意支持 `wasm32-wasip1` 的语言）：
  ```sh
  rustup target add wasm32-wasip1
  ```
- **免安装 .NET**：SDK 已内置 macOS 全架构 NativeAOT 原生打包校验工具 `tools/mexplug-pack`（同时支持 Apple Silicon 与 Intel Mac），解压即用。
- **最低宿主版本**：
  - `apiVersion: 3` 插件需要 **Mac Explorer 2.0.35+**（托管后台进程 `process.spawn` 需 SDK 2.2+，跨平台 `path.*` 需 SDK 2.3+）。
  - `apiVersion: 4` / A2UI v2 插件需要 **Mac Explorer 2.0.46+**；文件预览提供者协议需要 **Mac Explorer 2.0.48+**（配合本 SDK `3.3.0` 与 `macexplorer_plugin_sdk` `4.3.0`）。

SDK 目录结构：

| 目录或文件 | 用途 |
| :--- | :--- |
| `sdk/rust/` | Rust Guest SDK Crate（`macexplorer_plugin_sdk` **v4.3.0**，含 `export_plugin!`、`host::*`（含 `image.palette` / `path.*`）、`ui_v2::*` 47 项构造器、无状态文件预览请求与结果类型、`supports_feature`、`validate_surface_v2`、`PluginSurfaceV2Schema` / `SurfaceV2Patch` 链式构建器与可嵌套 `mock_host`） |
| `tools/mexplug-pack` | 免 .NET 依赖的 NativeAOT 原生打包校验工具（macOS Universal，支持 `--help` / `--version` / `--check`） |
| `src/SDK/`、`src/PackTool/` | 宿主契约与打包工具源码（供宿主集成或跨平台自行编译） |
| `API.md`、`README.md`、`CHANGELOG.md` | 完整协议说明与版本记录 |
| `sdk.json` | SDK 版本元信息（`apiVersion: 4`、`minWasmApiVersion: 3`、`a2UiVersion: 2`、`minimumHostVersionApiV4: "2.0.48"`）与示例仓库链接 |

---

## 2. 五分钟跑通官方示例插件

克隆官方示例仓库并运行一键脚本：

```sh
git clone https://github.com/3egirlsdream/Mac-Explorer-Plugins.git
cd Mac-Explorer-Plugins
./scripts/setup-sdk.sh
cargo test --workspace
./vendor/sdk/tools/mexplug-pack --version
./scripts/build-plugin.sh wasm-simple-plugin image-compare cover-studio photo-grid-contact folder-asset-picker svn-workspace
```

产物位于 `artifacts/<slug>/<slug>-<version>.mexplug`。打开 Mac Explorer **「设置 → 插件 → 导入插件 (.mexplug)…」** 确认权限后安装：
- `wasm-simple-plugin`：入门模板，`sizeToContent`、`host::capabilities()`、`progress`、`code_block`、`file_picker`、`checkbox`；
- `image-compare`：视觉对比，`zoom_viewport`、`compare_slider`、`local_button`、快捷键（`D1`–`D5`）；
- `cover-studio`：实时 Skia 矢量画布，`canvas` + `tile` 水印对象 + `rotation`/`anchor`/`blendMode` + 拖拽 `bindX`/`bindY`；
- `photo-grid-contact`：`responsive_grid`、`repeat`、`$item`/`$index`/`$parent`、`drop_zone`；
- `folder-asset-picker`：`imageUrl`、`adaptiveThumbnail`、`drop_zone` 拖入本地 SVG、`gt` 绑定；
- `svn-workspace`：三栏工作区、`workspace_split`、`tabs`、`table`、`diff_viewer`、`commit_input`、`openSurfaceV2` 动态菜单。
- `sample-preview-plugin`：无状态文件预览提供者，演示 `contributions.previews` 与 `preview_open` / `preview_render` / `preview_close`。

---

## 3. 清单格式（`plugin.json` · API v4）

```json
{
  "id": "com.yourcompany.my-v4-plugin",
  "name": "我的 A2UI v2 插件",
  "version": "1.0.0",
  "apiVersion": 4,
  "runtime": "wasm-wasip1",
  "entry": "my_plugin.wasm",
  "architecture": "wasm32",
  "icon": "compare",
  "iconFile": "icon.png",
  "category": "media",
  "summary": "卡片列表展示的一句话核心亮点（最多 240 字）",
  "tags": ["对比", "画布"],
  "description": "插件详情页展示的完整功能说明",
  "homepage": "https://macexplorer.top/developers/",
  "repository": "https://github.com/yourname/my-plugin",
  "changelog": "1.0.0 首次发布，接入 API v4 / A2UI v2。",
  "developer": "Your Studio",
  "paid": false,
  "trialDays": 0,
  "hasUserInterface": true,
  "permissions": [
    "files:read",
    "files:write-output",
    "tools:image",
    "tools:canvas",
    "clipboard"
  ],
  "limits": {
    "maxMemoryMb": 128,
    "maxDataMb": 64,
    "maxPreviewFileMb": 64
  },
  "settingsSchema": {
    "title": "插件设置",
    "fields": [
      { "id": "apiKey", "type": "password", "label": "API Key", "secret": true }
    ]
  },
  "commands": [
    {
      "id": "open",
      "title": "打开工作台…",
      "icon": "compare",
      "match": {
        "target": "files",
        "extensions": [".png", ".jpg", ".webp"],
        "minSelection": 1,
        "maxSelection": 20
      }
    }
  ],
  "contributions": {
    "previews": [
      {
        "id": "my-preview",
        "extensions": [".dwg", ".dxf"],
        "priority": 10
      }
    ]
  }
}
```

### 关键字段说明
- `apiVersion`：支持 `3`（兼容旧版）或 `4`（推荐，启用 A2UI v2）；`runtime` 固定为 `"wasm-wasip1"`；`architecture` 固定为 `"wasm32"`；`entry` 必须是以 `.wasm` 结尾的有效 WebAssembly 模块。
- `category`：开放平台分类标识，支持 `files`、`media`、`document`、`dev`、`ai`、`network`、`other`。
- `summary` / `tags` / `homepage` / `repository` / `changelog`：`summary` ≤ 240 字，`tags` 最多 6 项（每项 ≤ 24 字），`homepage` / `repository` 须为有效 `https://` 链接（≤ 512 字符），`changelog` ≤ 4000 字。
- `developer`：仅作本地导入展示参考；上传开放平台后由服务端绑定账号身份。
- `iconFile`：可选自定义图标相对路径（如 `"icon.png"`），支持 **PNG / WebP / JPEG** 且文件大小严格 **低于 50 KB**（推荐 `128×128` 或 `256×256` 正方形）。
- `icon`：内置 Fluent 图标键名，支持 `convert`、`document`、`image`、`pdf`、`table`、`code`、`video`、`audio`、`compress`、`options`、`apps`、`compare`、`svn`。
- `allowedCommands`：声明 `process:exec` 权限时必填，最多 32 项，仅允许列出纯命令名白名单（如 `["svn"]`、`["dotnet", "cargo"]`），禁止路径分隔符与通用 Shell / 提权解释器（`sh`、`bash`、`zsh`、`osascript`、`python`、`sudo` 等）。
- `contributions`：可选宿主扩展点声明（`sidebarItems` 最多 8 项、`fileDecorations`、`contextMenus` 最多 12 项、`previews` 最多 8 项）；声明了 `sidebarItems`、`contextMenus` 或 `previews` 时允许 `"commands": []`。`previews` 每项支持 1–32 个带点号的小写单扩展名，`priority` 范围 `-100..100`，且必须声明 `files:read` 权限。`requiresMarkers` / `markerDirectories` / `markerFiles` 各自最多 16 项（仅单级文件名/目录名，禁止 `/`、`\`、`.`、`..`），`fileDecorations.ttlSeconds` 范围 1–60 秒。
- `match.target`：`"files"`（默认）、`"directories"` 或 `"any"`；支持 `extensions`、`fileNames`、`textFiles` 或 `"anyFile": true`。`minSelection` / `maxSelection` 满足 `1 <= min <= max <= 1000`。
- `limits`：`maxMemoryMb`（16–512，默认 256）、`maxDataMb`（1–2048，默认 500）、`maxPreviewFileMb`（1–64，默认 64，仅预览提供者使用）。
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
| `network` | 通过宿主发起 HTTP/HTTPS 请求，并允许 `image.imageUrl` 加载远程图片 |
| `tools:hash` | 原生流式哈希（MD5 / SHA1 / SHA256 / SHA512） |
| `tools:zip` | 原生 ZIP 列表、安全解压与打包 |
| `tools:image` | 原生图像尺寸、转码与 EXIF 元数据读取 |
| `tools:pdf` | 原生 PDF 合并、转图、提文字与压缩 |
| `tools:document` | 原生文档与表格/结构化文本转换 |
| `tools:media` | 原生音视频转码、提音频、GIF 与抽帧 |
| `tools:canvas` | 原生 Skia 2D 声明式画布合成与文字测量 |
| `process:exec` | 受控调用 `allowedCommands` 白名单内的本机命令行工具（`process.exec` / `spawn` / `stop` / `list` / `readLogs`） |
| `workspace:pick` | 调起宿主文件夹选择器 RPC（`host.pickDirectory`）并持久化授权目录访问权 |
| `host:navigation` | 请求主程序打开已授权目录（新页签）或在终端中打开 |

> 注：`drop_zone` 拖入文件/文件夹时宿主会自动将对应路径加入临时授权根；`file_picker` UI 控件直接调起宿主文件选择器，不要求预先声明 `workspace:pick`（但若随后调用 `host.pickDirectory` RPC 则仍需声明）。在非保存、非目录模式下选择文件时，宿主会同步授予临时读取权限，并向绑定值写入 WASI 虚拟路径（例如 `/in/0/<文件名>`），插件可直接通过 `std::fs::read(path)` 读取。

---

## 4. 沙盒虚拟目录与 Wasm ABI

### 虚拟路径（WASI Preopens）
- `/in/0/<文件名>`、`/in/1/<文件名>`…：本次选中的文件（APFS 写时复制隔离挂载）；若选中文件夹则直接挂载为 `/in/0`、`/in/1`…。
- `/work`：本次调用专属临时输出目录（会话结束自动清理）。`PluginOutput.path` 须指向 `/work/...`。
- `/data`：插件私有持久化目录（按 `pluginId` 隔离，可用于存放模板、字体、缓存封面等）。

### Rust SDK 入口（最小 API v4 / A2UI v2 示例）

```rust
use macexplorer_plugin_sdk::*;
use serde_json::json;

export_plugin!(handle);

fn build_surface() -> PluginSurfaceV2Schema {
    let root = ui_v2::column(10.0, vec![
        ui_v2::text_bind(PluginUiV2Binding::template("你好，{name}！")),
        ui_v2::text_input("输入名字…", "name").id("name_input"),
        ui_v2::local_button(
            "重置",
            "secondary",
            vec![PluginLocalAction::set("name", json!("世界"))],
        ),
        ui_v2::button("提交", "primary", "submit"),
    ])
    .padding("16");

    PluginSurfaceV2Schema::new("main", "示例插件")
        .presentation("dialog")
        .size(460, 260)
        .size_to_content("height")
        .data("name", json!("Mac Explorer"))
        .shortcut(PluginSurfaceShortcut::action("Enter", "submit").with_modifiers(&["Meta"]))
        .root(root)
}

fn handle(action: &str, req_bytes: &[u8]) -> Result<Vec<u8>, String> {
    match action {
        "prepare" => {
            let prep = PluginPreparation::with_surface_v2(build_surface());
            serde_json::to_vec(&prep).map_err(|e| e.to_string())
        }
        "surface_event" => {
            let req: PluginSurfaceV2EventRequest =
                serde_json::from_slice(req_bytes).map_err(|e| e.to_string())?;
            let patch = if req.action_id == "submit" {
                SurfaceV2Patch::new()
                    .toast(format!("已收到：{}", req.data_str("name").unwrap_or("")), "info")
                    .result(PluginResult::default(), true)
            } else {
                SurfaceV2Patch::new()
            };
            serde_json::to_vec(&patch.build()).map_err(|e| e.to_string())
        }
        "execute" => serde_json::to_vec(&PluginResult::default()).map_err(|e| e.to_string()),
        _ => Err(format!("Unsupported action: {action}")),
    }
}
```

#### `handle` 动作分派表
- `"prepare"`：返回 `PluginPreparation`（宿主读取优先级：**`surface_v2 > surface > panel > form > configuration`**）。
- `"execute"`：执行处理并返回 `PluginResult`。
- `"open_surface"`：侧栏/页签直达打开界面，返回 `PluginSurfaceV2Schema`（或旧版 `PluginSurfaceSchema`）。
- `"surface_event"`：响应界面交互，返回 `PluginSurfaceV2Update`（推荐用 `SurfaceV2Patch` 构建）。
- `"ui_action"`：响应旧版交互式面板（`panel`）事件并返回最新 `PluginPanelSchema`。
- `"sidebar_badge"`：返回侧栏角标计数 `PluginSidebarBadgeResult`。
- `"decorate_directory"`：命中标记目录时返回 `PluginDecorateDirectoryResult`。
- `"load_menu"` / `"invoke_menu"`：动态右键菜单加载与执行；`PluginMenuInvokeResult` 支持 **`openSurfaceV2`**（优先于旧版 `openSurface`，自动支持 `"dialog"` 与 `"tab"`）。
- `"preview_open"` / `"preview_render"` / `"preview_close"`：无状态文件预览提供者协议，由宿主按扩展名与优先级调用，详见 5.4。
- `"check_access"`：付费插件授权与试用检查，返回 `PluginAccessResult`。

### 其他语言（Go / TinyGo / C / C++）底层 ABI
- **Guest 导出**：`memory`、`mep_alloc(i32) -> i32`、`mep_free(i32, i32)`、`mep_invoke(action_ptr, action_len, req_ptr, req_len) -> u64((resp_ptr << 32) | resp_len)`（UTF-8 JSON `{"ok":true,"result":...}` 或 `{"ok":false,"error":"..."}`）。
- **Host 导入（模块 `"macexplorer"`）**：
  - `host_call(op_ptr, op_len, req_ptr, req_len) -> i32`（返回响应字节长度，负值表示错误）
  - `host_read_response(dst_ptr, dst_len) -> i32`
  - `host_progress(json_ptr, json_len)`
  - `host_log(level, msg_ptr, msg_len)`（`0=INFO`, `1=WARN`, `2=ERROR`）

---

## 5. 原生工具箱（Host API 速查）

所有接受文件工具路径的参数均使用虚拟路径（`/in/...`、`/work/...`、`/data/...`）；`process.*` 与 `host.*` 使用已授权的本机目录路径：

| 操作名 (`op`) | 核心参数 | 返回示例 |
| :--- | :--- | :--- |
| `host.capabilities` | `{}`（无需权限） | 见下方 JSON 示例 |
| `hash.file` / `hash.bytes` | `algorithm` (`md5`/`sha1`/`sha256`/`sha512`), `path` 或 `text` / `base64` | `{ "algorithm": "sha256", "hex": "..." }` |
| `zip.list` / `zip.extract` / `zip.create` | `archive` / `destination` / `sources[]`, `output` | `{ "entries": [{ "name", "length", "compressedLength" }] }` / `{ "count": 5, "files": [...] }` / `{ "entries": 5, "bytes": 12345 }` |
| `image.info` / `image.convert` | `path` 或 `input`, `format`, `width`, `height`, `options` | `{ "width": 1920, "height": 1080 }` / `{ "outputPath": "/work/...", "outputFiles": [...], "warnings": [] }` |
| `image.palette` | `path`, `count`（可选 `1–8`，默认 `5`） | `{ "colors": ["#264653", "#2A9D8F", ...] }`（需 `tools:image`；过滤极白／极黑中性色，纯黑白图自动回退） |
| `exif.read` | `path` | `{ "width", "height", "orientation", "make", "model", "lensMake", "lensModel", "focalLength", "focalLength35mm", "fNumber", "exposureTime", "shutterSpeedValue", "exposureBiasValue", "iso", "dateTimeOriginal", "dateTime", "software", "artist", "copyright", "imageDescription" }` |
| `canvas.render` / `canvas.measureText` | `width`, `height`, `backgroundColor`, `format`, `quality`, `output`, `crop`, `layers[]` | `{ "width", "height", "bytes" }` / `{ "width", "height" }` |
| `pdf.fromImages` / `pdf.merge` / `pdf.toImages` / `pdf.toText` / `pdf.compress` | `inputs[]` 或 `input`, `format`, `options` | `{ "outputPath", "outputSubdirectory", "outputFiles", "warnings" }` |
| `document.convert` / `media.convert` | `input`, `format`, `options` | `{ "outputPath", "outputSubdirectory", "outputFiles", "warnings" }` |
| `process.exec` | `executable`, `args[]`, `cwd`, `timeoutSeconds`（1–300，默认 30）, `maxOutputBytes`, `executableSettingKey` | `{ "notFound": false, "executable", "resolvedPath", "exitCode": 0, "stdout", "stderr", "truncated": false, "timedOut": false }` |
| `process.spawn` | `executable`, `args[]`, `cwd`, `label`, `executableSettingKey`, `startupWaitMs`（0–2500）, `maxLogBytes`（默认 512 KB，上限 2 MB） | `{ "notFound": false, "jobId", "pid", "executable", "resolvedPath", "cwd", "label", "running": true, "exitCode", "output", "stderr", "startedAt", "exitedAt", "logLength" }` |
| `process.stop` | `jobId` | `{ "jobId", "stopped": true, "running": false, "exitCode", "output" }` |
| `process.list` | `includeExited`（默认 `true`） | `{ "jobs": [{ "jobId", "pid", "executable", "resolvedPath", "cwd", "label", "running", "exitCode", "startedAt", "exitedAt", "logLength" }] }` |
| `process.readLogs` | `jobId`, `offset`, `maxBytes`（可选） | `{ "jobId", "running", "exitCode", "offset", "nextOffset", "text", "truncated" }` |
| `host.pickDirectory` / `listAuthorizedDirectories` / `revokeAuthorizedDirectory` | `title`, `initialPath` / `path` | `{ "cancelled": false, "path": "..." }` / `{ "directories": [...] }`（需 `workspace:pick`） |
| `host.openFolder` / `host.openTerminal` | `path` | `{ "ok": true }`（需 `host:navigation`） |
| `clipboard.readText` / `clipboard.writeText` | `text` | `{ "text": "..." }` / `{ "ok": true }` |
| `http.request` | `url`, `method`, `headers`, `body` / `bodyBase64`, `contentType`, `responseBase64`, `timeoutSeconds`（1–180，响应上限 20 MB） | `{ "status": 200, "ok": true, "headers": {...}, "body": "..." }` |
| `http.download` | `url`, `output`（虚拟路径）, `headers`, `timeoutSeconds`（1–300） | `{ "status": 200, "bytes": 102400 }` |
| `http.uploadFile` | `url`, `path`（虚拟路径）, `fieldName`（默认 `"file"`）, `method`（默认 `"POST"`）, `fields`, `headers`, `timeoutSeconds`（1–300） | `{ "status": 200, "ok": true, "body": "..." }` |
| `storage.get` / `set` / `delete` / `listKeys` | `key`, `value`, `prefix` | `{ "value": "..." }` / `{ "keys": [...] }` |
| `secrets.get` / `set` / `delete` | `key`, `value` | `{ "value": "..." }` |
| `fs.stat` / `fs.list` | `path` | `{ "exists": true, "isDirectory": false, "size": 1024 }` / `{ "entries": [{ "name", "isDirectory", "size" }] }` |
| `path.info` / `path.join` / `path.relative` / `path.equals` | `path` 或 `base`, `parts[]` 或 `root`, `path` 或 `left`, `right` | 无需权限的纯内存跨平台路径计算（虚拟路径始终保持 POSIX `/`） |

#### `host.capabilities` 真实返回示例
```json
{
  "apiVersion": 4,
  "a2UiVersion": 2,
  "components": [
    "flex", "row", "column", "wrap", "grid", "responsive_grid", "dock",
    "split_pane", "overlay", "box", "card", "pane", "pane_header", "pane_footer",
    "tabs", "expander", "scroll", "divider", "spacer", "empty_state", "drop_zone",
    "repeat", "list", "table",
    "text", "icon", "badge", "chip", "banner", "progress",
    "button", "segmented", "slider", "toggle", "checkbox", "text_input",
    "number_input", "select", "color_picker", "file_picker",
    "image", "canvas", "zoom_viewport", "compare_slider", "diff_viewer",
    "markdown", "code_block"
  ],
  "bindingOps": [
    "path", "format", "template", "expr", "equalsValue", "notEqualsValue",
    "gt", "gte", "lt", "lte", "notEmpty", "negate", "all", "any", "map", "fallback"
  ],
  "localActionOps": ["set", "toggle", "clear", "append", "remove", "increment", "reset"],
  "patchOps": ["replace", "update", "remove", "appendChild", "insertChild", "clearChildren"],
  "canvasFeatures": [
    "rect", "gradient", "image", "svg", "text", "line", "qr",
    "rotation", "anchor", "blendMode", "tile", "livePointer",
    "srcRect", "flipX", "flipY", "tone", "blurMask"
  ],
  "features": ["preview-v1", "stateless-render"]
}
```

### 5.1 2D 画布合成协议（`canvas.render` & 实时 `canvas` 节点）

- 颜色字符串支持 `#RGB`、`#RRGGBB` 或 `#AARRGGBB`（例如 `#80000000` 表示 50% 透明黑色）。
- 阴影对象 `shadow`：`{ "dx": 0, "dy": 8, "blur": 16, "color": "#50000000", "only": false }`。
- 画布根字段：
  - `width` / `height`：整数像素，范围 `1–16384`，总像素 ≤ `64,000,000`；实时预览组件 `canvas` 最大边长 `2048`，带 `16ms` 节流。
  - `backgroundColor`（默认 `#FFFFFFFF`）、`format`（`"jpg"` 默认 | `"png"` | `"webp"`）、`quality`（`1–100`，默认 `95`）、`output`（输出虚拟路径，仅 `canvas.render` 需要）、`crop`（可选 `{ "x", "y", "width", "height" }`）。
- **所有图层通用高级变换与混合字段（A2UI v2）**：
  - `clipRect`：`{ "x", "y", "width", "height" }`。
  - `rotation`：顺时针旋转角度（度数，`RotateDegrees`）。
  - `anchor`：旋转锚点，支持 `"topleft"` / `"top-left"`、`"center"` 或 `[ax, ay]` 数组（未传时 `text` 图层默认为 `(x, y)`，其他图层默认几何中心 `(x + w/2, y + h/2)`）。
  - `blendMode`：`"multiply"`、`"screen"`、`"overlay"`、`"darken"`、`"lighten"`、`"softlight"` / `"soft-light"`、`"hardlight"` / `"hard-light"`、`"difference"`；其他值或省略为 `"normal"`（`SrcOver`）。
  - **`tile`（平铺水印对象，必须是 JSON Object，传布尔值会被忽略！）**：
    ```json
    "tile": {
      "spacingX": 220,
      "spacingY": 160,
      "staggerX": 110,
      "margin": 0,
      "angle": -24
    }
    ```
    - `spacingX` / `spacingY` 最小值被钳制为 `24`（默认 `240` / `180`）；`staggerX` 默认 `spacingX * 0.5`；`margin` 默认 `0`；`angle` 默认取图层 `rotation`；最多绘制 **256** 个瓦片。
    - 在实时 `canvas` 节点里，建议用 `ui_v2::canvas_tile(...)` 构造，并可配合 `opacity: { "$expr": "tileWatermark ? 0.35 : 0" }` 动态显隐水印。
- **实时画布动态绑定与指针交互**：
  - `layers[]` 内任意深度的属性（包括 `tile.spacingX`、`color`、`text`、`opacity`）均可使用 `{ "$bind": "key" }` 或 `{ "$expr": "..." }` 绑定 `DataModel`！
  - `canvas` 节点支持 `bindX` / `bindY`（或 `bindings.pointerX` / `bindings.pointerY`），拖拽/点击时先将归一化坐标（`0..1`，保留 4 位小数）写入 `DataModel`，再触发 `on.pointerDown` / `on.pointerDrag`，事件 `payload` 为 `{ "x": 0.4215, "y": 0.6180 }`。
- 七种图层类型字段：
  1. **`rect`**：`x`, `y`, `width`, `height`, `cornerRadius`, `opacity`（0–1）, `color`, `strokeColor`, `strokeWidth`, `shadow`。
  2. **`gradient`**：`x`, `y`, `width`, `height`, `startColor`, `endColor`, `direction`（`"vertical"` 默认 | `"horizontal"`）, `cornerRadius`。
  3. **`image`**：`path`（虚拟路径，自动校正 EXIF 旋转）, `x`, `y`, `width`, `height`, `fit`（`"contain"` 默认 | `"cover"` | `"fill"`）, `srcRect`（可选裁剪 `{ "x", "y", "width", "height", "normalized": true }`；传 `srcRect` 时宿主按原始分辨率解码以保持清晰度）, `flipX`, `flipY`, `cornerRadius`, `blurRadius`, `blurMask`（可选渐进模糊蒙版 `{ "type": "linear" | "radial", "angle": 90, "startOffset": 0, "endOffset": 1, "invert": false }`；`startOffset`/`endOffset` 为归一化 `0..1` 区间，`radial` 默认以图层几何中心为圆心、半径为 `max(width, height) * 0.7`）, `tone`（可选非破坏色调 `{ "grayscale": false, "warmth": -1..1, "contrast": -1..1, "vignette": 0..1 }`）, `opacity`, `whiteToTransparent`, `shadow`。
  4. **`svg`**：`path` 或 `svgText`, `x`, `y`, `width`, `height`, `tintColor`。
  5. **`text`**：`text`（或 `spans[]` + `wrapWidth`；普通 `text` 在 Mac Explorer `2.0.46` 中会忽略 `\n`，需兼容 `2.0.46` 时请拆成多个 `text` 图层或使用 `spans[]`；新版宿主起已原生支持 `\n` / `\r\n` 多行绘制）, `x`, `y`, `align`（`"left"` | `"center"` | `"right"`）, `fontSize`（默认 `24`）, `fontFamily`, `fontPath`, `fontWeight`（`"regular"` | `"light"` | `"medium"` | `"semibold"` | `"bold"`）, `italic`, `color`, `opacity`, `letterSpacing`, `maxWidth`（超宽自动缩字号）, `baseline`（默认 `false`）, `shadow`。
  6. **`line`**：`x1`, `y1`, `x2`, `y2`, `strokeWidth`, `color`。
  7. **`qr`**：`data`（或 `text`，纯 C# ISO/IEC 18004 Byte 模式 ECC M，版本 1–4，跨平台可用；**最大容量 62 UTF-8 字节**，超长时宿主静默跳过绘制）, `x`, `y`, `width`, `height`, `color`（默认 `#000000`）, `backgroundColor`（可选）, `quietZone`（`0–6`，默认 `2`）, `opacity`。
- **`canvas.measureText`**：传入与 `text` 图层一致的字体/字号/`text`（或 `spans` + `wrapWidth`），返回 `{ "width": 120.5, "height": 28.0 }`。

### 5.2 文件转换与媒体参数（`image.convert` / `pdf.*` / `document.convert` / `media.convert`）

| 类别 | 对应 `op` | 合法 `format` 枚举（忽略大小写） | 常用 `options` 字段 |
| :--- | :--- | :--- | :--- |
| 图片 | `image.convert` | `Png`, `Jpg`, `Webp`, `Heic`, `Tiff`, `Ico`, `Icns` | `quality`（1–100）, `resizeMode`（`"original"` \| `"scale"` \| `"max-edge"`）, `scalePercent`（10–200）, `maxEdge`（64–8192）, `stripMetadata` |
| PDF | `pdf.fromImages` / `pdf.merge` / `pdf.toImages` / `pdf.toText` / `pdf.compress` | `ImagesToPdf`, `PdfMerge`, `PdfCompress`, `PdfToPng`, `PdfToJpg`, `PdfToTxt`, `PdfToMarkdown` | `pdfPageLayout`（`"fit-image"` \| `"a4"`）, `pdfCompressionLevel`（`"light"` \| `"balanced"` \| `"small"`）, `pageRange`, `pdfDpi`, `enableOcr`, `orderedSourcePaths` |
| 文档与表格 | `document.convert` | `Docx`, `Pdf`, `Html`, `Markdown`, `Txt`, `Xlsx`, `Csv`, `Tsv`, `Json`, `Yaml`, `Xml`, `Utf8` | `exportAllSheets`, `normalizeLineEndings` |
| 音视频 | `media.convert` | `Mp4`, `M4a`, `Wav`, `Gif`, `VideoFramePng` | `videoPreset`（`"high"` \| `"balanced"` \| `"small"`）, `videoCodec`（`"h264"` \| `"hevc"`）, `gifFps`, `gifMaxWidth`, `gifMaxSeconds`, `audioBitrateKbps` |

> 返回对象包含 `outputPath`、`outputFiles[]`（`{ path, suggestedName, subdirectory }`）与 `warnings[]`。

### 5.3 Rust SDK（`macexplorer_plugin_sdk` v4.3.0）核心封装

- **强类型 Host API**：在基础 `host::*` 上新增 `image_palette(virtual_path, count)`、`canvas_render_typed`、`canvas_measure_text_typed`、`image_convert_typed`、`pdf_op_typed`、`document_op_typed`、`media_convert_typed`、`http_download_with_timeout`、`process_spawn_with_options`（支持 `max_log_bytes`）。
- **无状态文件预览封装**：`preview` 模块导出 `PluginPreviewOpenRequest`、`PluginPreviewPageInfo`、`PluginPreviewOpenResult`、`PluginPreviewRenderRequest`、`PluginPreviewRenderResult`、`PluginPreviewCloseRequest`，并提供 `PREVIEW_FEATURES` 与 `PluginUiV2Capabilities::supports_feature`。
- **A2UI v2 全量构建器**：`ui_v2::*` 完整覆盖 47 项组件（包含 `zoom_viewport`、`compare_slider`、`diff_viewer`、`commit_input`），另提供 `canvas_tile`、`table_column`、`local_button`、`text_bind`、`image_path`、`image_url`、`chip_bound`、`expander_bound` 与全套 `PluginUiStyle`/属性链式修饰方法。
- **静态校验器与协议常量**：`validate_surface_v2(&schema) -> Vec<String>` 在单元测试里直接检查组件目录名、重复节点 ID、`localOn`/快捷键操作名、`expr` 长度/括号/引号/14 函数白名单，以及 `canvas` 图层约束（`tile` 必须为对象、禁止 `gradient.angle`、`qr.data` ≤ 62 UTF-8 字节、`image.tone` 数值范围）；配套常量 `A2UI_V2_COMPONENTS`、`A2UI_V2_BINDING_OPS`、`A2UI_V2_LOCAL_ACTION_OPS`、`A2UI_V2_PATCH_OPS`、`A2UI_V2_CANVAS_FEATURES`、`EXPR_ALLOWED_FUNCTIONS`。
- **可嵌套 Mock 测试框架**：`mock_host::with_mock` 自动保存/恢复外层拦截器，支持安全嵌套；新增 `mock_host::with_recording_mock` 记录全部宿主调用序列及 `mock_host::default_capabilities_json()`。
- **跨平台工具解析**：macOS 自动扫描 Homebrew、`~/.dotnet`、`~/.cargo/bin`、`~/.local/bin`、`~/.volta/bin`、`~/.docker/bin`、`/usr/local/go/bin` 等；Windows 自动扫描 `TortoiseSVN`/`SlikSvn`/`VisualSVN`、`dotnet`、`nodejs`、`Go`、`CMake`、`Git`、`Docker`、`scoop`、`chocolatey`、`pnpm`、`Volta`、`Python`、`VS Code` 等。Windows 无原生转换助手时常见位图自动回退 SkiaSharp（PDF/音视频暂仅 macOS 提供）。

### 5.4 文件预览提供者协议（`preview-v1` · API v4）

- **清单声明**：在 `contributions.previews` 中声明 `id`、`extensions[]` 与 `priority`，例如 `{ "id": "dwg-preview", "extensions": [".dwg", ".dxf"], "priority": 10 }`；宿主按 `priority` 降序、`pluginId` 升序、`providerId` 升序选择已启用插件，每个插件最多 8 个提供者。
- **权限与配额**：声明预览提供者必须包含 `files:read`；`limits.maxPreviewFileMb` 可为单个插件设置 1–64 MiB 预览文件上限，超出时宿主直接提示文件过大而不启动 Worker。
- **无状态请求**：`preview_render` 请求携带 `sessionId`、`providerId`、`file`、`pageIndex`、`targetWidthPx`、`targetHeightPx`、`scaleFactor`、`outputDir`、`renderSeq` 与 `culture`，**不包含主题字段**；插件不得依赖 `preview_open` 的内存状态，任意空闲 Worker 都必须能独立完成任意页渲染。
- **输入与输出**：宿主将输入文件按会话暂存为 `/work/.preview-in/<sessionId>/<文件名>`；插件须将渲染图片写入 `outputDir`（即 `/work/preview/<sessionId>/`）并在结果中返回同一虚拟路径。宿主拒绝 `data:` URI、越界路径、符号链接/重解析点、超过 32 MiB 的图片与无法解码的内容。
- **动作与结果**：`preview_open` 返回 `pageCount`、可选 `defaultAspectRatio`、`pages[]`、`title`、`supportsZoom`、`warnings`；`preview_render` 返回 `path`、`widthPx`、`heightPx`、可选 `format` 与 `pageAspectRatio`；`preview_close` 仅做会话级清理且可安全忽略。
- **宿主能力与缓存**：`host.capabilities` 的 `features` 包含 `preview-v1` 与 `stateless-render`；宿主为每个预览面板保留最多 6 页 / 32 MiB 位图内存缓存，并使用 128 MiB / 7 天 TTL 的磁盘页缓存，缓存键不包含主题。临时压缩包解压目录不落盘缓存。
- **官方示例**：`sample-preview-plugin` 完整演示 `.mepvw` 示例格式的无状态分页 PNG 渲染与单页失败场景，可在 `Mac-Explorer-Plugins/plugins/sample-preview-plugin` 查看。

---

## 6. A2UI v2 声明式界面规范（API v4）

### 6.1 全部 47 项组件目录与关键属性/事件

| 分类 | 组件名（`type`） | 关键属性 / 事件与注意事项 |
| :--- | :--- | :--- |
| 布局（14） | `flex`, `row`, `column`, `wrap`, `grid`, `responsive_grid`, `dock`, `split_pane`, `overlay`, `box`, `card`, `pane`, `pane_header`, `pane_footer` | `padding` / `margin` 采用 Avalonia 顺序：`"all"`、`"h,v"` 或 `"left,top,right,bottom"`；`responsive_grid` 支持 `minItemWidth`、`minColumns`、`maxColumns`、`columns`、`itemAspectRatio` |
| 容器与交互区（7） | `tabs`, `expander`, `scroll`, `divider`, `spacer`, `empty_state`, `drop_zone` | `tabs` 子节点用 `tabId`/`tabTitle`/`tabIcon`（绑定 `value` 或 `activeTab`）；`drop_zone` 支持 `acceptExtensions`、`allowMultiple`（默认 `true`）、`allowDirectories`（默认 `true`），`on.drop` payload 为 `{ "files": [{ "path", "name", "isDirectory", "size" }], "value": [...] }` |
| 数据与模板（3） | `repeat`, `list`, `table` | `repeat` 支持 `layout`（`column`/`row`/`flex`/`wrap`/`responsive_grid`）、`keyField`、`emptyText`、`scrollable`；`list` 预设行项支持 `{ "id", "title", "subtitle?", "detail?", "badge?", "badgeTone?", "badgeColor?", "rightText?", "icon?", "tooltip?", "checked?" }`，开启 `checkable: true` 时勾选触发 `on.check`（payload：`{ "itemId", "checked" }`）；`table` 的 `columns[]` 为 `{ "key", "title", "width" (默认 "*"), "sortable", "align", "template" }`，`clientSort`（默认 `true`），`on.sort` 为 `{ sortColumn, sortDirection }`，`on.select` 为 `{ itemId, value }` |
| 展示（6） | `text`, `icon`, `badge`, `chip`, `banner`, `progress` | `progress` 的 `value`（或 `progress`）自动钳制在 `0..100` |
| 输入与动作（10） | `button`, `segmented`, `slider`, `toggle`, `checkbox`, `text_input`, `number_input`, `select`, `color_picker`, `file_picker` | `number_input` 自动最小宽度 `96`（`max >= 100` 或 `step < 1` 时为 `116`）；`color_picker` 输出 `#RRGGBB`（`A=255`）或 `#AARRGGBB`；`file_picker` `mode` 为 `"file"`/`"directory"`/`"save"`，支持 `allowMultiple`、`extensions`、`title`、`suggestedName`、`buttonLabel` |
| 视觉与预览（5） | `image`, `canvas`, `zoom_viewport`, `compare_slider`, `diff_viewer` | `image` 支持 `path`、`imageUrl`（需 `network`）、`fallbackPath`、`adaptiveThumbnail`、`fit`、`checkerboard`、`cornerRadius`、`opacity`、`percent`、`clipLeft`/`clipRight`、`blendDifferencePath`、`flicker`/`flickerMs` |
| 富文本与代码（2） | `markdown`, `code_block` | 原生渲染，复用全局 8px / 6px 滚动条与等宽字体 |

### 6.2 绑定、作用域与安全表达式（`expr`）

- **作用域变量（`repeat` / 模板列内）**：`$item`、`$index`、`$count`、`$itemId`、`$parent.<field>`，支持数组下标 `items[0].title`。
- **绑定操作符（16 个）**：`path`、`format`、`template`、`expr`、`equalsValue`、`notEqualsValue`、`gt`、`gte`、`lt`、`lte`、`notEmpty`、`negate`、`all`、`any`、`map`、`fallback`（注意：`fallback` / `path_or` 仅在解析结果为 `null` 或键缺失时生效，空字符串 `""` 不会触发回退；如需把 `""` 也当作缺省，请在插件侧预处理或使用 `expr` 判断）。
- **安全表达式引擎（非 JS AST）**：
  - 限制：`MaxLength = 512`、`MaxDepth = 16`、`MaxSteps = 128`；除以零/取模零返回 `null`。
  - 字面量：数字、`'...'`/`"..."`（支持 `\n`、`\t`、`\r` 及转义字符）、`true`、`false`、`null`。
  - 标识符：`[a-zA-Z_$][a-zA-Z0-9_$.\[\]]*`（支持 `$item.id`、`$parent.showExif`、`items[0].name`）。
  - 运算符优先级（低 → 高）：`? :`、`||`、`&&`、`== !=`、`> >= < <=`、`+ -`、`* / %`、一元 `! - +`、括号 `()`。
  - **14 个纯函数白名单**：`min`, `max`, `clamp`, `round(x[, digits])`, `floor`, `ceil`, `abs`, `len`, `upper`, `lower`, `trim`, `coalesce`, `concat`, `string`。

### 6.3 快捷键、`localOn`、`patchNodes` 与更新执行顺序

- **快捷键（`shortcuts`）**：`key` 通过 Avalonia `Key` 枚举不区分大小写解析（**注意顶部数字键须写 `"D0"`–`"D9"`，不能写 `"0"`–`"9"`**）；`modifiers` 支持 `Meta`/`Cmd`、`Control`/`Ctrl`、`Alt`/`Option`、`Shift`。触发时先同步执行 `localActions`，再派发 `actionId`（`eventType: "shortcut"`）。
- **`localOn` 执行顺序**：点击/交互时先同步执行全部 `localActions`（`set`/`toggle`/`clear`/`append`/`remove`/`increment`/`reset`），再检查是否存在非空 `on[eventName]`；**若未配置或为空白字符串则完全跳过 IPC**（可用 `ui_v2::local_button` 构建零 IPC 按钮）。
- **事件 `payload` 绑定**：`on[eventName]` 对应的 `props.payload` 支持递归使用 `{ "$bind": "$item.index" }` 与 `{ "$expr": "..." }`，派发前按当前节点作用域解析 `$item`、`$index`、`$count`、`$parent`、`$itemId`。无法求值的字段会被省略，不会把占位对象原样发送给插件；重复模板中同时会自动补充 `itemId`，显式静态字段保持不变。
- **`patchNodes` 语义**：`update` 对 `Props`、`Bindings`、`Style`、`On`、`LocalOn` 做浅合并（若补丁节点 `type` 为空或默认值 `"column"` 则保留原节点 `type`）；`insertChild` 在 `index` 越界时自动追加到末尾。
- **`PluginSurfaceV2Update` 应用顺序**：
  1. `patchData` / `removeDataKeys`（先删除 `removeDataKeys`，再写入 `patchData`）；
  2. `validationErrors`（写入 `__errors.<field>`）；
  3. `replaceRoot` 或 `patchNodes`；
  4. `focusNodeId`；
  5. `title` / `subtitle` / `headerActions` / `statusText`；
  6. `hostActions`；
  7. `completed`（为 `true` 时关闭弹窗并提交 `result` 后立即返回）；
  8. 未完成时的内联 `result`（提交输出文件 / 写入剪贴板）；
  9. `confirmModal` / `formModal` / `childSurfaceV2` / `childSurface`。
- **`PluginHostAction` 类型**：`toast`（仅 `severity == "error"` 显示错误样式，其他等级均按成功提示展示）、`copy_text`、`open_folder`、`open_terminal`、`refresh_directory`、`navigate_surface`、`open_plugin_settings`。
- **数据量与运行限制**：`DataModel` 上限 1,024 项、单值 2 MiB、总计 8 MiB；单次事件回传（推荐声明 `sendDataKeys`）上限 1 MiB；JSON-RPC 单行上限 8 MiB；单次 `surface_event` 超时 180 秒；单条日志 2,048 字符 / 每插件 256 KiB。

### 6.4 动态主题画刷与阴影键（`PluginUiStyle`）

- **背景/表面**：`WorkspaceContentBrush`, `WorkspaceSurfaceBrush`, `WorkspaceStripeBrush`, `WorkspaceDividerBrush`, `SurfaceBackgroundBrush`, `SurfaceBrush`, `SurfaceElevatedBrush`, `SurfaceMutedBrush`
- **交互态**：`InteractionHoverBrush`, `InteractionSelectedBrush`, `InteractionSelectedHoverBrush`
- **文字**：`TextPrimaryBrush`, `TextSecondaryBrush`, `TextMutedBrush`, `TextSubtleBrush`, `TextDisabledBrush`, `TextOnAccentBrush`
- **语义色**：`AccentBrush`, `AccentHoverBrush`, `SuccessBrush`, `WarningBrush`, `DangerBrush`, `GitSuccessBgBrush`, `GitWarningBgBrush`, `GitDangerBgBrush`
- **阴影（`shadow`）**：`"none"`、`"sm"`（`ControlSurfaceShadow`）、`"card"`（`SurfaceCardShadow`）、`"surface"`（`SettingsSurfaceShadow`）。

### 6.5 五大宿主扩展点（`contributions`）
- `sidebarItems`：向侧栏独立「插件」分组注入入口与数字角标（`badgeAction`），点击直达主窗口新页签。
- `fileDecorations`：声明 `markerDirectories` / `markerFiles`（如 `[".svn"]`），仅在命中目录异步调用 `decorate_directory` 渲染状态角标。
- `contextMenus`：声明选区与空白处动态右键菜单（`requiresMarkers` 剪枝、`load_menu` 懒加载与 `invoke_menu` 执行，可返回 `openSurfaceV2`）。
- `previews`：声明文件扩展名与优先级，由宿主在超级预览、信息面板、画廊与分栏内嵌预览中调用无状态分页渲染协议；预览失败或未匹配时回退缩略图并可一键前往插件市场搜索匹配插件。

> 完整示例与 API v4 审计报告详见独立仓库 [Mac-Explorer-Plugins](https://github.com/3egirlsdream/Mac-Explorer-Plugins)（`docs/sdk-v4-a2ui-v2-audit.md`）。

---

## 7. 账号、付费与试用

清单声明 `"paid": true` 与 `"trialDays": 7` 时，宿主在点击命令前调用 `check_access`（传入宿主维护的防篡改 `PluginTrial`）：
- 返回 `status` 字符串枚举：`Allowed`、`TrialAvailable`、`TrialExpired`、`LoginRequired`、`PurchaseRequired`、`Failed`。
- 登录表单与账号管理通过 `PluginFormSchema` / `formModal` 完成，凭证保存在 `secrets` 中。

---

## 8. 打包、验证与发布

```sh
./tools/mexplug-pack --help                  # 查看用法
./tools/mexplug-pack --version               # 显示 SDK 与协议版本
./tools/mexplug-pack --check <构建输出目录>   # 仅校验不输出 .mexplug
./tools/mexplug-pack <构建输出目录> <插件名.mexplug>
```

> 若通过浏览器下载 SDK ZIP 后首次运行被 macOS 拦截，执行 `xattr -dr com.apple.quarantine tools/mexplug-pack` 即可放行。

打包工具会自动执行以下校验与拦截，并精确输出字段名、当前值与合法范围：
- 拒绝路径越界、符号链接、重复文件与覆盖已有输出；
- 校验 `plugin.json`（含 `apiVersion` 1–4、权限白名单、`allowedCommands` 禁 Shell、`limits` 范围、`commands` 与 `contributions` 约束、预览提供者扩展名/优先级与 `maxPreviewFileMb`）、`.wasm` 魔数（`\0asm`）及 `iconFile`（PNG/WebP/JPEG 魔数且严格 < 50 KB）；
- **强制拒绝包含任何原生 Mach-O 二进制**；
- 打包成功后打印完整 SHA-256 校验值。

发布流程：
1. 打开 [MacExplorer开放平台 · 开发者中心](https://macexplorer.top/developers/console) 登录账号；
2. 拖入 `.mexplug`，核对清单预览；
3. 上传并通过后端校验后自动上架，客户端「设置 → 插件 → 发现」或 [插件市场](https://macexplorer.top/developers/) 均可获取。

## 许可

SDK、示例与打包工具采用 MIT 许可；主程序内嵌的 WAMR 运行时采用 Apache-2.0 WITH LLVM-exception。
