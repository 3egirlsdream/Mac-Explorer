# 版本记录

## 2.0.3

- Rust Guest SDK（`macexplorer_plugin_sdk` `3.1.0`）补齐缺失的原生 Host API 封装：`host::hash_bytes`、`host::hash_bytes_base64`、`host::zip_list`、`host::http_upload_file`、`host::storage_list_keys`、`host::setting_get`、`host::fs_stat`、`host::fs_list`，以及强类型结构体（`ZipEntry`、`FsStat`、`FsEntry`、`ImageInfo`、`ExifInfo`、`CanvasRenderResult`、`TextMetrics`、`ConversionResult`）。
- 新增 `PluginFile::display_name()` / `effective_path()`、`PluginInvocation::param_str/bool/i64/f64()`、`PluginPanelActionRequest::payload_*/form_*()` 辅助方法，并为非 `wasm32` 目标提供安全空桩，支持插件直接在本机运行 `cargo test` 单元测试。
- 全面补齐开发文档（`API.md` 与官网 `docs.html`）：完整记录 `canvas.render` / `canvas.measureText` 六类图层协议、全部 31 个文件转换 `format` 枚举与 `options` 参数、`exif.read` 全字段、`http.*` 高级参数及声明式 UI JSON 示例；修正离线 `API.md` 相对链接与版本要求一致性。

## 2.0.2

- `plugin.json` 新增可选自定义插件图标字段 `iconFile`（如 `"iconFile": "icon.png"`），支持 PNG / WebP / JPEG 格式，严格限制文件大小 **低于 50 KB**；客户端与开放平台优先展示自定义图标，未提供时自动回退内置 `icon` 矢量图标。
- `tools/mexplug-pack` 与开放平台上传校验同步新增自定义图标路径、图片魔数与 `< 50 KB` 体积拦截。
- 同步补充市场扩展清单元数据（`category`、`summary`、`tags`、`homepage`、`repository`、`changelog`）。

## 2.0.1

- 打包校验工具全面升级为 **NativeAOT 原生可执行文件 `tools/mexplug-pack`**（macOS `arm64` + `x86_64` Universal 通用二进制），开发者打包 `.mexplug` **无需再安装 .NET SDK**。
- 保留 `src/PackTool/` 完整源码供审计或跨平台自行构建。

## 2.0.0

- 全面升级至 **API v3 · WAMR WebAssembly（`wasm-wasip1` / `wasm32`）** 沙盒架构，适配 NativeAOT 主程序；插件一次编译全架构通用、免 Apple 签名公证。
- 新增 Rust Guest SDK（`sdk/rust/macexplorer_plugin_sdk`）与示例 `examples/WasmSimplePlugin`。
- 扩展选区匹配支持文件夹（`target: "directories"`）与混合选区（`target: "any"`），支持纯动作零输出与原地修改。
- 新增宿主声明式 UI 协议：`PluginFormSchema`（紧凑表单）、`PluginPanelSchema`（交互式双栏面板与滚动自动加载）、`PluginResultViewSchema`（只读摘要）。
- 开放标准化原生工具箱 Host API：`hash.*`、`zip.*`、`image.*`、`exif.read`、`canvas.render`/`measureText`、`pdf.*`、`document.*`、`media.*`、`clipboard.*`、`http.*`、`storage.*`、`secrets.*`、`fs.*`。
- 新增显式权限声明（`permissions`）、资源配额（`limits`）与打包工具 Mach-O / Wasm 魔数安全拦截。
- 配套 Mac Explorer {{MINIMUM_HOST_VERSION}}，支持官网版插件市场与 App Store 本地导入。

## 1.0.1

- 新增批量处理：匹配支持 `maxSelection` 多选，一次调用接收多个同类型文件，每个输出通过 `SourcePath` 指明对应的输入文件。
- 新增后台任务面板进度：`PluginProgress.ShowInTaskPanel` 与 `TaskTitle`，插件按需创建任务并更新进度；未声明的调用不再自动占用任务面板。
- 执行阶段超时按文件数递增：`120 + 30 × (文件数 − 1)` 秒。
- 配套 Mac Explorer 1.0.45，.NET 10，Avalonia 12.0.4。

## 1.0.0

- 首个完整 SDK：基础接口、独立窗口支持、打包工具及两个示例。
- 支持文件匹配、配置、执行、进度、取消、账号授权和宿主试用快照。
- 配套 Mac Explorer 1.0.44，.NET 10，Avalonia 12.0.4。
