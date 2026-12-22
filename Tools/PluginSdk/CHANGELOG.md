# 版本记录

## 3.3.0

- **API v4 无状态文件预览提供者协议（`preview-v1`）**：
  - 清单 `contributions.previews` 新增文件预览扩展点：每个插件最多 8 个提供者，每个提供者支持 1–32 个单扩展名，`priority` 范围 `-100..100`，声明时必须包含 `files:read` 权限。
  - 新增 `preview_open`、`preview_render`、`preview_close` 动作。`preview_render` 请求自带 `PluginFile` 且不携带主题，任意空闲 Worker 均可独立渲染；插件将 PNG 写入本次会话的 `/work/preview/<sessionId>/`，由宿主负责界面、主题、缓存与安全路径校验。
  - 新增 `limits.maxPreviewFileMb`（1–64，默认 64）与宿主能力 `features: ["preview-v1", "stateless-render"]`。
- **Rust Guest SDK v4.3.0（`macexplorer_plugin_sdk`）**：
  - 新增 `preview` 模块及 `PluginPreviewOpenRequest`、`PluginPreviewPageInfo`、`PluginPreviewOpenResult`、`PluginPreviewRenderRequest`、`PluginPreviewRenderResult`、`PluginPreviewCloseRequest` 强类型封装。
  - `PluginUiV2Capabilities` 新增 `features` 字段与 `supports_feature` 辅助方法，`mock_host::default_capabilities_json()` 同步返回预览能力。
- **打包器与文档**：
  - `mexplug-pack` 与开放平台统一校验预览提供者数量、重复 ID、扩展名格式、优先级、权限和预览文件大小上限，并允许仅声明 `previews` 的插件使用 `"commands": []`。
  - 新增官方无状态预览示例 `Mac-Explorer-Plugins/plugins/sample-preview-plugin`，同步更新 `API.md`、SDK README 与开放平台开发文档。

## 3.2.1

- **Rust Guest SDK v4.2.1（`macexplorer_plugin_sdk`）**：
  - 增强 `validate_surface_v2` 的 `canvas` 图层静态校验：拦截旧版 `gradient.angle`（提示改用 `direction: "vertical" | "horizontal"`）、校验字面量 `qr.data`/`qr.text` 不超过 **62 UTF-8 字节**，以及校验 `image.tone` 数值范围（`warmth`/`contrast` 为 `-1..=1`，`vignette` 为 `0..=1`）。
  - 新增 `API.md` 快速开始示例同款编译与静态校验单测，防止文档与代码签名再次漂移。
- **文档完善（`API.md` / 开放平台 `/developers/docs`）**：
  - 修正 `API.md` 4 节 Rust SDK 快速开始示例代码为 `macexplorer_plugin_sdk` v4.2.1 真实导出签名。
  - 补齐 `file_picker` 读取授权返回虚拟路径说明（`/in/...`，可直接 `std::fs::read`）。
  - 补齐 `qr` 图层 Byte 模式容量上限（**≤ 62 UTF-8 字节**）及超长静默跳过说明。
  - 补齐 `list` `checkable: true` 数据项字段与 `on("check")` 回调载荷（`itemId`/`checked`）速查说明。
  - 补齐 `image.blurMask` 单位（`0..1` 归一化）、`radial` 圆心与半径规则、`canvas` `text` 换行兼容说明及 `path_or` 空字符串行为说明。
- **宿主修复（随下一版 Mac Explorer 发布生效）**：
  - `PluginCanvasRenderer` 的普通 `text` 图层新增 `\n` / `\r\n` 多行居中/右对齐/自动缩字号绘制支持。
  - `PluginFormDialog`（含插件安装权限确认弹窗）补齐回车默认确认（多行输入框内不拦截）与 `Escape` 取消。

## 3.2.0

- **2D 画布合成协议扩展（`canvas.render` & 实时 `canvas`）**：
  - 新增纯 C# 跨平台 **`qr` 二维码图层**（ISO/IEC 18004 Byte 模式、ECC Level M、版本 1–4，支持 `data`、`color`、`backgroundColor`、`quietZone`、`opacity`）。
  - `image` 图层新增 **`srcRect`**（归一化/像素裁剪，带 `srcRect` 时宿主按原分辨率解码）、**`flipX` / `flipY`**（水平/垂直翻转）、**`tone`**（`grayscale`、`warmth`、`contrast`、`vignette`）与 **`blurMask`**（线性/径向渐进模糊蒙版）。
- **新增 `image.palette` 宿主接口（`tools:image`）**：使用 Skia 量化提取照片高辨识主色（过滤极白／极黑中性色并在纯黑白图片时自动回退），返回 `{ "colors": ["#RRGGBB", ...] }`。
- **Rust Guest SDK v4.2.0（`macexplorer_plugin_sdk`）**：新增 `host::image_palette(virtual_path, count)`，并在 `A2UI_V2_CANVAS_FEATURES` 与宿主 `PluginUiV2Capabilities.Current.CanvasFeatures` 中同步补齐 `"qr"`、`"srcRect"`、`"flipX"`、`"flipY"`、`"tone"`、`"blurMask"`。
- **宿主修复**：`file_picker` 非保存/非目录选择现已同步授予临时读取权限。

## 3.1.0

- **API v4 / A2UI v2 契约补全**：
  - `PluginMenuInvokeResult` 新增 `openSurfaceV2`（宿主优先使用 `openSurfaceV2`，兼容回退 `openSurface`），动态右键菜单可直接打开完整 A2UI v2 弹窗或页签。
  - 修正表达式安全引擎文档为实际实现的 **14** 个纯函数（`min`/`max`/`clamp`/`round`/`floor`/`ceil`/`abs`/`len`/`upper`/`lower`/`trim`/`coalesce`/`concat`/`string`）。
- **Rust Guest SDK v4.1.0（`macexplorer_plugin_sdk`）**：
  - 补齐 `ui_v2::*` 全部 **47** 项强类型构造器（新增 `zoom_viewport`、`compare_slider`、`diff_viewer`、`commit_input`），并提供 `canvas_tile`、`table_column`、`local_button`、`text_bind`、`image_path`、`image_url`、`chip_bound`、`expander_bound` 及完整 `PluginUiStyle` / 属性链式修饰方法。
  - 新增 `validate_surface_v2` 本地静态校验器与协议常量（`A2UI_V2_COMPONENTS`、`A2UI_V2_BINDING_OPS`、`A2UI_V2_LOCAL_ACTION_OPS`、`A2UI_V2_PATCH_OPS`、`A2UI_V2_CANVAS_FEATURES`、`EXPR_ALLOWED_FUNCTIONS`），可直接在 `cargo test` 拦截组件名拼写、重复节点 ID、`localOn`/快捷键操作、表达式白名单与画布 `tile` 非对象错误。
  - 补齐 `PluginSurfaceV2Schema`、`PluginSurfaceShortcut`、`PluginLocalAction`、`PluginUiAction`、`PluginConfirmModal` 与 `SurfaceV2Patch` 链式构建器；`PluginSurfaceV2EventRequest` 兼容 `a2UiVersion` 别名并补充 `payload_f64` / `payload_i64` / `payload_array` / `data_i64` / `data_array` / `data_strings` / `form_*` 辅助方法。
  - 新增类型化 Host API 封装（`canvas_render_typed`、`canvas_measure_text_typed`、`image_convert_typed`、`pdf_op_typed`、`document_op_typed`、`media_convert_typed`、`http_download_with_timeout`、`process_spawn_with_options`）。
  - `mock_host::with_mock` 支持安全嵌套保存/恢复，新增 `mock_host::with_recording_mock` 与 `mock_host::default_capabilities_json()`。
- **打包工具 `mexplug-pack` 体验升级**：新增 `--help`/`-h`、`--version`/`-V`、`--check <dir>` 干跑校验模式，以及精确到字段名、当前值与合法范围的中文错误提示。
- **文档与元信息全面同步**：`sdk.json` 升级至 `apiVersion: 4` / `a2UiVersion: 2` / `minWasmApiVersion: 3` / `minimumHostVersionApiV4: "2.0.45"`；`API.md` 完整记录 47 项组件、画布 `tile` 对象与 `blendMode`/`anchor`/`rotation` 协议、14 函数表达式语法、动态主题画刷与阴影键、`PluginHostAction` 行为、`localOn` / `patchNodes` / `PluginSurfaceV2Update` 执行顺序与完整 API v4 示例。

## 2.3.0

- **跨平台路径 Host API（`path.*`，无需额外权限）**：新增纯计算、零 I/O 的 `path.info`、`path.join`、`path.relative`、`path.equals`，由宿主统一通过 `PlatformPath` / `System.IO.Path` 计算真实磁盘路径并返回平台标识（`windows` / `osx` / `linux`）、大小写敏感性及正斜杠相对路径，同时保持 `/work`、`/data`、`/in/...` 虚拟沙盒路径严格使用 POSIX `/`。
- **扩展点请求预计算字段**：`PluginDecorateDirectoryRequest`、`PluginDynamicMenuRequest`、`PluginMenuInvokeRequest` 新增可选字段 `relativeDirectory` 与 `platform`（向后兼容旧插件）。
- **Rust Guest SDK v3.6.0（`macexplorer_plugin_sdk`）**：新增 `host::path_info`、`host::path_join`、`host::path_relative`、`host::path_equals` 与 `PathInfo` / `PathRelativeResult` 类型，并补充对应请求结构体可选字段。

## 2.2.0

- **托管后台进程 Host API（`process:exec`）**：新增 `process.spawn`、`process.stop`、`process.list`、`process.readLogs`，支持插件非阻塞启动并管理多个并发长驻进程（每插件上限 16 个运行中 / 32 条最近记录，单任务 512 KB–2 MB 环形日志缓冲，`startupWaitMs` 0–2500ms 快速捕捉启动失败），在插件停用、卸载或主程序退出时由宿主自动终止进程树。
- **工具链自动解析与长耗时增强**：`process.exec` 超时上限提升至 300 秒；宿主内置搜索 macOS 常见开发工具目录（`~/.dotnet`、`/usr/local/share/dotnet`、`~/.cargo/bin`、`~/.local/bin`、`~/.volta/bin`、`~/.docker/bin`、`/usr/local/go/bin`、Homebrew OpenJDK、Docker 等），支持 `executableSettingKey` 与 `~/` 展开，并在执行时自动将目标工具目录前置注入子进程 `PATH`。
- **A2UI 紧凑加载态与 Worker 自愈**：将底部全宽进度条替换为状态栏/标题栏原地淡入的 `12×12` 紧凑加载环（160ms 防闪烁、零布局抖动），`refreshIntervalSeconds` 轮询静默执行；单次 `surface_event` 超时提升至 180 秒，且 Wasm Worker 异常退出时自动重建会话恢复。
- **Rust Guest SDK v3.5.0（`macexplorer_plugin_sdk`）**：新增 `host::process_spawn`、`host::process_stop`、`host::process_list`、`host::process_read_logs` 与强类型结果结构体（`ProcessSpawnResult`、`ProcessStopResult`、`ManagedProcessInfo`、`ProcessLogsResult`）。

## 2.1.1

- **A2UI 数据回传控制**：`PluginSurfaceSchema` 新增 `sendDataKeys`（Rust：`send_data_keys`），仅回传界面事件需要的顶层 DataModel 键，避免超大列表随每次交互往返；省略时保持回传全部键的兼容行为。
- **体积与协议上限**：DataModel 限制为 1,024 项、单值 2 MiB、总计 8 MiB，单次事件回传超过 1 MiB 会被拒绝；JSON-RPC 单行消息上限 8 MiB，Base64 图片解码、图标缩放与插件日志同步采用有界资源控制。
- **Rust Guest SDK v3.4.0（`macexplorer_plugin_sdk`）**：补充 `send_data_keys` 强类型字段及字节/像素限制说明。

## 2.1.0

- **A2UI 可组合声明式 UI（`PluginSurfaceSchema`）**：支持独立弹窗（`dialog`）与主窗口新页签（`tab`）双宿主承载，内置本地响应式 `DataModel`、复合条件绑定（`all`）以及 18+ 原生组件目录（`pane` / `pane_header` / `pane_footer`、`split_pane`、`zoom_viewport`、`compare_slider`、`diff_viewer`、增强版 `list` / `segmented` / `text_input` / `badge` / `empty_state` 等），支持 `hideHeader`、底部工作区状态栏、`ChildSurface` 子弹窗、`HostActions`（含 `open_plugin_settings`）与跨页签刷新广播（`notifySurfaceIds`）。
- **受控命令行（`process:exec`）与持久化目录授权（`workspace:pick` / `host:navigation`）**：清单新增 `allowedCommands` 白名单，宿主与打包器双层拦截 `sh`/`bash`/`zsh`/`osascript`/`sudo` 等通用 Shell 与提权器，无 Shell 直调参数数组。
- **四大宿主扩展点（`contributions`）**：支持在侧边栏独立「插件」分组注册入口与实时角标（`sidebarItems`）、按目录标记（如 `.svn`）渲染文件列表状态徽标（`fileDecorations`）、选中与空白处懒加载动态右键菜单（`contextMenus`）以及主窗口插件页签。
- **Rust Guest SDK v3.3.0（`macexplorer_plugin_sdk`）**：新增 `ui::*` 强类型组件构建器、`SurfacePatch` 增量补丁、`PluginPreparation::with_surface/with_form/with_panel`、全部新 Host API 与可在宿主机直接运行 `cargo test` 的安全 `mock_host` 测试框架。
- **精简 SDK 压缩包结构**：不再在 ZIP 内打包旧示例，全部官方示例插件统一迁移并持续维护在独立仓库 `https://github.com/3egirlsdream/Mac-Explorer-Plugins`（含 `wasm-simple-plugin`、`image-compare`、`svn-workspace` 及 16 款实用插件）。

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
