# Mac Explorer Plugin SDK {{SDK_VERSION}}（API v3 · Wasm）

## 环境

- 构建 Wasm 插件：Rust 工具链 + `wasm32-wasip1` 目标（`rustup target add wasm32-wasip1`），或任意支持 WASI Preview 1 的语言（Go / TinyGo / C / C++）。
- 打包与校验 `.mexplug`：**免安装 .NET**，直接使用 SDK 内置的 macOS 全架构 NativeAOT 工具 `./tools/mexplug-pack`（Apple Silicon 与 Intel Mac 通用）。
- 安装运行：Mac Explorer {{MINIMUM_HOST_VERSION}} 或更新版本（全架构通用，免 Apple 签名公证）。
- 本 SDK 为 {{SDK_VERSION}}，对应插件协议 **API v3（`wasm-wasip1` / `wasm32`）**。

## 五分钟开始

解压整个 ZIP，在解压后的 SDK 根目录执行：

```sh
cargo build --manifest-path examples/WasmSimplePlugin/Cargo.toml --target wasm32-wasip1 --release
mkdir -p out/WasmSimplePlugin
cp examples/WasmSimplePlugin/target/wasm32-wasip1/release/wasm_simple_plugin.wasm out/WasmSimplePlugin/
cp examples/WasmSimplePlugin/plugin.json out/WasmSimplePlugin/
./tools/mexplug-pack out/WasmSimplePlugin WasmSimplePlugin.mexplug
```

在 Mac Explorer 的 **设置 → 插件 → 导入插件 (.mexplug)…** 中安装生成的包：
- 右键本地 `.txt` / `.md` → **Wasm 工具示例 → 生成文本副本…**（声明式配置表单 + 输出新文件）；
- 右键任意文件 → **Wasm 工具示例 → 计算 SHA-256 校验值**（纯动作零输出 + 自动复制 + 结果摘要弹窗）；
- 右键任意文件夹 → **Wasm 工具示例 → 打包为 ZIP**（目录匹配 + 原生 ZIP 打包）。

## 目录说明

- `sdk/rust/`：Rust Guest SDK Crate（`macexplorer_plugin_sdk`，含 `export_plugin!` 与全部 Host API 封装）。
- `examples/WasmSimplePlugin/`：完整可运行的 Wasm 插件示例。
- `tools/mexplug-pack`：免 .NET 依赖的 NativeAOT 原生打包校验工具（macOS Universal，校验 `.wasm` 魔数、自定义图标 `iconFile` 格式与 `< 50 KB` 限制、拒绝 Mach-O 与符号链接、输出 SHA-256）。
- `packages/` & `src/`：宿主契约 `MacExplorer.PluginSdk` 与 `mexplug-pack` 源码（如需在 Linux/Windows 自行编译或宿主集成可使用）。
- `API.md`：完整清单格式、权限、虚拟目录、原生工具箱 Host API、声明式 UI 与发布说明。

## 许可

SDK、示例及打包工具采用 MIT 许可；第三方依赖保留各自许可证，见 `THIRD-PARTY-NOTICES.md`。
