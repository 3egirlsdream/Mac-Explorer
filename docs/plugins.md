# Mac Explorer 插件 SDK 开发指南（API v3 · Wasm）

Mac Explorer 2.0+ 主程序采用 NativeAOT 编译，插件系统全面升级为 **API v3 · WAMR WebAssembly（WASI Preview 1）** 沙盒架构：

- **一次编译，全架构通用**：插件编译为平台无关的 `wasm32-wasip1` 字节码（`.wasm`），同时兼容 Apple Silicon / Intel Mac 与 Windows `x64` / `arm64`（`MExplorer`），**无需 Apple 开发者证书签名公证**。
- **双层安全隔离**：运行在内置自签名 Helper（`MacExplorer.PluginWorker`）与 WAMR 无 JIT 解释器沙盒内，官网版与 App Store 版共用完全一致的沙盒引擎。
- **宿主声明式 UI**：插件无需自带任何 GUI 框架，只需返回 JSON 即可由主程序以原生紧凑 macOS 风格渲染表单、交互式双栏面板与结果摘要。
- **原生工具箱（Host API）**：图片/EXIF、2D Skia 画布合成、ZIP、哈希、PDF、文档、音视频、剪贴板、HTTP、隔离 KV 存储与凭证存储由宿主原生提供，大文件零拷贝处理。

---

## 1. 准备环境

- [下载完整 SDK](https://macexplorer.top/developers/sdk)（最新 `MacExplorer-PluginSDK-2.3.0.zip`），解压后保留整个目录。
- **官方示例仓库**：所有示例插件已统一维护在 [github.com/3egirlsdream/Mac-Explorer-Plugins](https://github.com/3egirlsdream/Mac-Explorer-Plugins)（不再打包进 SDK 压缩包）。
- 安装 **Rust 工具链** 并添加 WASI 目标（也可使用 Go / TinyGo / C / C++ 等任意支持 `wasm32-wasip1` 的语言）：
  ```sh
  rustup target add wasm32-wasip1
  ```
- **免安装 .NET**：SDK 已内置 macOS 全架构 NativeAOT 原生打包校验工具 `tools/mexplug-pack`（同时支持 Apple Silicon 与 Intel Mac），解压即用。
- 使用 **Mac Explorer 2.0.35** 或更新版本安装与调试插件；使用 `process.spawn` 等托管后台进程能力需搭配 SDK v2.2.0+，使用跨平台 `path.*` API 与 `relativeDirectory` / `platform` 预计算字段需搭配最新宿主与 SDK v2.3.0+。

SDK 目录结构：

| 目录或文件 | 用途 |
| :--- | :--- |
| `sdk/rust/` | Rust Guest SDK Crate（`macexplorer_plugin_sdk` v3.6.0，含 `export_plugin!`、`host::*`（含 `path.*`）、托管后台进程、`ui::*`、`SurfacePatch` 与 `mock_host`） |
| `tools/mexplug-pack` | 免 .NET 依赖的 NativeAOT 原生打包校验工具（macOS Universal） |
| `src/SDK/`、`src/PackTool/` | 宿主契约与打包工具源码（供宿主集成或跨平台自行编译） |
| `API.md`、`README.md`、`CHANGELOG.md` | 完整协议说明与版本记录 |
| `sdk.json` | SDK 版本元信息与官方示例仓库链接 |

---

## 2. 五分钟跑通官方示例插件

克隆官方示例仓库并运行一键脚本：

```sh
git clone https://github.com/3egirlsdream/Mac-Explorer-Plugins.git
cd Mac-Explorer-Plugins
./scripts/setup-sdk.sh
cargo test --workspace
./scripts/build-plugin.sh wasm-simple-plugin image-compare svn-workspace dev-launcher
```

产物位于 `artifacts/<slug>/<slug>-<version>.mexplug`。打开 Mac Explorer **「设置 → 插件 → 导入插件 (.mexplug)…」** 确认权限后安装：
- `wasm-simple-plugin`：体验声明式配置表单、SHA-256 校验与文件夹 ZIP 打包；
- `image-compare`：选中任意两张图片体验 A2UI 独立弹窗与零延迟拉帘/叠图对比；
- `svn-workspace`：体验侧栏「插件」分组、文件状态徽标、动态右键菜单、三栏工作区与受控 `svn` 命令行；
- `dev-launcher`：体验多语言开发项目扫描、依赖体检、多项目并行托管后台启动（`process.spawn` / `stop` / `list` / `readLogs`）与实时日志。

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
- `icon`：内置 Fluent 图标键名，支持 `convert`、`document`、`image`、`pdf`、`table`、`code`、`video`、`audio`、`compress`、`options`、`apps`、`compare`、`svn`。
- `allowedCommands`：声明 `process:exec` 权限时必填，最多 32 项，仅允许列出纯命令名白名单（如 `["svn"]`、`["dotnet", "cargo"]`），禁止包含路径分隔符或通用 Shell / 提权解释器（`sh`、`bash`、`zsh`、`osascript`、`python`、`sudo` 等）。
- `contributions`：可选宿主扩展点声明（`sidebarItems` 最多 8 项、`fileDecorations`、`contextMenus` 最多 12 项）；当声明了扩展点入口时允许 `"commands": []`。其中 `requiresMarkers` / `markerDirectories` / `markerFiles` **各自最多 16 项**（仅允许单级文件名或目录名，禁止 `/`、`\`、`.`、`..`），`fileDecorations.ttlSeconds` 范围 1–60 秒。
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
| `process:exec` | 受控调用 `allowedCommands` 白名单内的本机命令行工具，支持短命令执行（`process.exec`）与托管后台进程（`process.spawn` / `stop` / `list` / `readLogs`）；无 Shell、参数数组直调、禁止通用 Shell/提权解释器 |
| `workspace:pick` | 调起宿主文件夹选择器并持久化授权目录访问权 |
| `host:navigation` | 请求主程序打开已授权目录（新页签）或在终端中打开 |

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
        "prepare" => { /* 返回 PluginPreparation（可选 form / panel / surface） */ }
        "execute" => { /* 执行处理并返回 PluginResult */ }
        "ui_action" => { /* 响应旧版交互式面板事件并返回最新 PluginPanelSchema */ }
        "open_surface" => { /* 侧栏/页签直达打开 A2UI Surface，返回 PluginSurfaceSchema */ }
        "surface_event" => { /* 响应 A2UI 事件，返回 SurfacePatch / PluginSurfaceUpdate */ }
        "sidebar_badge" => { /* 返回侧栏角标计数 PluginSidebarBadgeResponse */ }
        "decorate_directory" => { /* 命中标记目录时返回文件状态徽标 */ }
        "load_menu" | "invoke_menu" => { /* 动态右键菜单加载与执行 */ }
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

所有接受文件工具路径的参数均使用虚拟路径（`/in/...`、`/work/...`、`/data/...`），大文件在宿主侧零拷贝流式执行；`process.*` 与 `host.*` 使用已授权的本机目录路径：

| 操作名 (`op`) | 核心参数 | 返回示例 |
| :--- | :--- | :--- |
| `hash.file` / `hash.bytes` | `algorithm` (`md5`/`sha1`/`sha256`/`sha512`), `path` 或 `text` / `base64` | `{ "algorithm": "sha256", "hex": "..." }` |
| `zip.list` / `zip.extract` / `zip.create` | `archive` / `destination` / `sources[]`, `output` | `{ "entries": [{ "name", "length", "compressedLength" }] }` / `{ "count": 5, "files": [...] }` / `{ "entries": 5, "bytes": 12345 }` |
| `image.info` / `image.convert` | `path` 或 `input`, `format`, `width`, `height`, `options` | `{ "width": 1920, "height": 1080 }` / `{ "outputPath": "/work/...", "outputFiles": [...], "warnings": [] }` |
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
| `http.request` | `url`, `method`, `headers`, `body` / `bodyBase64`, `contentType`, `responseBase64`, `timeoutSeconds`（1–180，响应上限 20 MB） | `{ "status": 200, "ok": true, "headers": {...}, "body": "..." }`（或 `bodyBase64`） |
| `http.download` | `url`, `output`（虚拟路径）, `headers`, `timeoutSeconds`（1–300） | `{ "status": 200, "bytes": 102400 }` |
| `http.uploadFile` | `url`, `path`（虚拟路径）, `fieldName`（默认 `"file"`）, `method`（默认 `"POST"`）, `fields`（额外表单文本键值）, `headers`, `timeoutSeconds`（1–300） | `{ "status": 200, "ok": true, "body": "..." }` |
| `storage.get` / `set` / `delete` / `listKeys` | `key`, `value`, `prefix` | `{ "value": "..." }` / `{ "keys": [...] }` |
| `secrets.get` / `set` / `delete` | `key`, `value` | `{ "value": "..." }` |
| `fs.stat` / `fs.list` | `path` | `{ "exists": true, "isDirectory": false, "size": 1024 }` / `{ "entries": [{ "name", "isDirectory", "size" }] }` |
| `path.info` / `path.join` / `path.relative` / `path.equals` | `path` 或 `base`, `parts[]` 或 `root`, `path` 或 `left`, `right` | 无需额外权限的纯内存跨平台路径计算（底层复用宿主 `System.IO.Path` / `PlatformPath`，支持 Windows 盘符、UNC、大小写不敏感比较；`/work`、`/data`、`/in/...` 虚拟路径始终保持 POSIX `/`） |

### 5.1 2D 画布合成协议（`canvas.render` & `canvas.measureText`）

- 颜色字符串支持 `#RGB`、`#RRGGBB` 或 `#AARRGGBB`（例如 `#80000000` 表示 50% 透明黑色）。
- 阴影对象 `shadow` 通用格式：`{ "dx": 0, "dy": 8, "blur": 16, "color": "#50000000", "only": false }`。
- 画布根字段：
  - `width` / `height`：整数像素，范围 `1–16384`，且 `width × height` 不超过 `64,000,000` 像素；宿主会对渲染请求做全局串行预算控制；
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

### 5.3 Rust SDK（`macexplorer_plugin_sdk` 3.6.0）便捷封装

- `host::*` 完整覆盖全部 Host API：`hash_file` / `hash_bytes` / `hash_bytes_base64`、`zip_list` / `zip_extract` / `zip_create`、`image_info` / `image_info_typed` / `image_convert`、`exif_read` / `exif_read_typed`、`canvas_render` / `canvas_measure_text`、`pdf_op` / `document_op` / `media_convert`、`clipboard_read_text` / `clipboard_write_text`、`http_request` / `http_download` / `http_upload_file`、`storage_get` / `storage_set` / `storage_delete` / `storage_list_keys` / `setting_get`、`secret_get` / `secret_set` / `secret_delete`、`fs_stat` / `fs_list`、**跨平台路径四件套**（`path_info` / `path_join` / `path_relative` / `path_equals`，配套 `PathInfo` / `PathRelativeResult`，零额外权限，且扩展点请求 `decorate_directory` / `load_menu` / `invoke_menu` 附带可选 `relative_directory` 与 `platform`）、`process_exec`、**托管后台进程四件套**（`process_spawn` / `process_stop` / `process_list` / `process_read_logs`，配套强类型结果 `ProcessSpawnResult` / `ProcessStopResult` / `ManagedProcessInfo` / `ProcessLogsResult`）、`pick_directory` / `list_authorized_directories` / `revoke_authorized_directory`、`open_folder` / `open_terminal`。
- **工具路径自动解析、Windows 兼容性与托管进程约束（SDK 2.2+ / 2.3+）**：macOS 下宿主自动扫描 `PATH`、Homebrew 及常见开发工具目录（`~/.dotnet`、`/usr/local/share/dotnet`、`~/.cargo/bin`、`~/.local/bin`、`~/.volta/bin`、`~/.docker/bin`、`/usr/local/go/bin`、`/opt/homebrew/opt/openjdk*/bin`、`/Applications/Docker.app/Contents/Resources/bin` 等）；Windows 下自动扫描 `TortoiseSVN` / `SlikSvn` / `VisualSVN`、`dotnet`、`nodejs`、`Go`、`CMake`、`Git`、`Docker`、`scoop`、`chocolatey`、`WindowsApps`、`pnpm`、`Volta`、`Python`、`VS Code` 等目录，支持 `~/` 与 `~\` 展开、严格 UTF-8 → CP936/ACP 回退解码及未授权 `cwd` 前置拦截。Windows 无原生转换助手时，`image.info` 与常见位图（PNG/JPG/WebP/ICO/ICNS + SVG）转码自动回退 SkiaSharp（HEIC/RAW/TIFF 明确报错），画布文字默认回退 `Microsoft YaHei UI` → `Segoe UI`；PDF 与音视频引擎暂仅 macOS 提供。托管后台进程按插件隔离，单插件最多并发运行 16 个、保留 32 条记录，停用/卸载/主程序退出时自动清理进程树。
- `ui::*` 强类型 A2UI 组件构造器（`ui::row` / `column` / `grid` / `split_pane` / `overlay` / `card` / `image` / `zoom_viewport` / `compare_slider` / `diff_viewer` / `list` / `slider` / `segmented` / `toggle` / `text_input` / `banner` 等）与 `SurfacePatch` 增量更新构包器，配合 `PluginPreparation::with_surface(...)` 与 `PluginHostAction::open_plugin_settings()` 消除手写弱类型键名错误。
- `mock_host::with_mock(|op, req| ..., || ...)`：在非 `wasm32` 目标上提供线程局部 Mock 拦截器，可直接用 `cargo test` 零依赖完成含 `process.exec` / `process.spawn` / `process.readLogs` / `image.info` / `storage.get` 的全链路事件流单测。

---

## 6. 宿主声明式 UI 与扩展点（v3.2 · A2UI）

1. **紧凑配置表单（`PluginPreparation.form`）**：支持 `text`、`password`、`multiline`、`number`（支持 `aspectRatioGroup` 联动宽高）、`toggle`、`select`、`segmented`、`checkbox`、`note`，可通过 `sections` 分组，用户提交后值自动写入 `invocation.parameters`。
2. **交互式双栏面板（`PluginPreparation.panel`）**：适合模板库、在线素材市场、分步预览等场景；支持 `headerActions`、`leftPane`/`rightPane` 卡片列表与封面缩略图、搜索框、滚动自动加载下一页以及 `formModal`。
3. **A2UI 积木式声明界面（`PluginPreparation.surface` / `open_surface` + `surface_event`）**：
   - 支持以独立弹窗（`presentation: "dialog"`）或**主窗口新页签**（`presentation: "tab"`，路由 `__plugin:<pluginId>:<surfaceId>`）呈现。
   - **响应式 DataModel 本地绑定**：界面树与数据模型分离，滑块、拉帘分割线、分段切换、缩放平移等高频交互直接在宿主 UI 线程 60/120fps 实时刷新，零 Wasm 往返延迟；交互事件返回 `PluginSurfaceUpdate`（支持 `patchData` 局部更新、`replaceRoot`、`confirmModal`、`formModal`、`childSurface` 与 `hostActions`）。含列表或大字段的界面应在 Surface Schema 中声明 `sendDataKeys`，仅回传当前交互需要的顶层键；省略时会回传全部键，单次事件回传超过 1 MiB 会被拒绝，DataModel 总量限制为 1,024 项、单值 2 MiB、总计 8 MiB。
   - **紧凑加载态与运行稳定性（SDK 2.2+）**：异步执行 `surface_event` 时，宿主在状态栏圆点槽位或标题栏右侧原地淡入 12×12 紧凑加载环（160ms 防闪烁延迟，不挤压任何布局）；`refreshIntervalSeconds` 定时轮询全程静默执行。单次 `surface_event` 超时上限提升至 180 秒，Wasm Worker 异常退出时宿主会在下次交互自动重建会话。
   - **协议与日志上限**：宿主与 Worker 的 JSON-RPC 单行消息上限为 8 MiB，单条插件日志保留最多 2,048 字符、每个插件日志总量最多 256 KiB；超限响应会返回明确错误，超长 stderr 日志会截断。
   - **内置通用积木目录（18+）**：
     - 布局：`row`、`column`、`grid`、`split_pane`（支持 `GridSplitter` 多栏可调宽）、`overlay`（层叠）、`card`、`scroll`、`divider`、`spacer`、`empty_state`
     - 视觉与预览：`image`（支持透明度/裁切/棋盘底纹/像素差值高亮/快速闪烁）、`zoom_viewport`（滚轮缩放与拖拽平移）、`compare_slider`（交互式拉帘分割线）、`diff_viewer`（直接复用内置双栏/统一 Diff 预览器）
     - 展示与输入：`text`、`badge`、`banner`、`list`（支持勾选框、行内快捷操作、右键菜单与触底加载）、`button`、`segmented`、`slider`、`toggle`、`text_input`（自动 220ms 搜索防抖）、`select`
4. **四大宿主扩展点（`plugin.json` `contributions`）**：
   - `sidebarItems`：向侧栏独立「插件」分组注入工作区入口与数字角标（通过 `badgeAction` 刷新，支持折叠、整组与组内拖拽排序），点击直达主窗口新页签。
   - `fileDecorations`：声明 `markerDirectories` / `markerFiles`（如 `[".svn"]`），仅在命中目录自动异步调用 `decorate_directory` 渲染文件列表/网格/分栏彩色状态角标（未命中目录零开销）。
   - `contextMenus`：声明文件选区与空白处动态右键菜单（支持 `requiresMarkers` 剪枝、`load_menu` 懒加载与 `invoke_menu` 执行）。
5. **纯动作与结果摘要（`PluginResult`）**：`outputs` 允许为空数组 `[]`；可单独返回 `clipboardText`、`notification`、`modifiedPaths` 或 `resultView`。

> 完整示例已全部维护在 [Mac-Explorer-Plugins](https://github.com/3egirlsdream/Mac-Explorer-Plugins)（含 `plugins/image-compare`、`plugins/svn-workspace`、`plugins/dev-launcher`、`plugins/wasm-simple-plugin` 及 16 款实战插件），实战开发反馈与改进路线详见 [sdk-v32-findings.md](sdk-v32-findings.md)。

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
1. 打开 [MacExplorer开放平台 · 开发者中心](https://macexplorer.top/developers/console) 登录账号；
2. 拖入 `.mexplug`，核对清单预览（ID、版本、分类、运行时、权限与命令）；
3. 上传并等待后端校验通过后自动上架，官网版用户可在客户端「设置 → 插件 → 发现」一键安装，所有用户也可在 [MacExplorer开放平台 · 插件市场](https://macexplorer.top/developers/) 直接下载 `.mexplug` 到本地导入。

> 开放平台站点（官网 `https://macexplorer.top/`、开发文档 `https://macexplorer.top/developers/docs`、SDK `https://macexplorer.top/developers/sdk`、开发者中心 `https://macexplorer.top/developers/console`）均使用无 `.html` 后缀的规范路径。若网页端暂不可用，也可直接调用插件市场后端接口 `https://thankful.top/api/PluginMarket/`（依次执行 `Login` → `UploadToken` → 直传七牛 `uploadUrl` → `Complete`）完成发布。

## 许可

SDK、示例与打包工具采用 MIT 许可；主程序内嵌的 WAMR 运行时采用 Apache-2.0 WITH LLVM-exception。
