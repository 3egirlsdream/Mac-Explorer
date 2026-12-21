# Mac Explorer Plugin SDK {{SDK_VERSION}}（API v3 · Wasm）

## 环境

- 构建 Wasm 插件：Rust 工具链 + `wasm32-wasip1` 目标（`rustup target add wasm32-wasip1`），或任意支持 WASI Preview 1 的语言（Go / TinyGo / C / C++）。
- 打包与校验 `.mexplug`：**免安装 .NET**，直接使用 SDK 内置的 macOS 全架构 NativeAOT 工具 `./tools/mexplug-pack`（Apple Silicon 与 Intel Mac 通用）。
- 安装运行：Mac Explorer {{MINIMUM_HOST_VERSION}} 或更新版本（全架构通用，免 Apple 签名公证）。
- 本 SDK 为 {{SDK_VERSION}}，对应插件协议 **API v3（`wasm-wasip1` / `wasm32`）**，配套 Rust Guest SDK `macexplorer_plugin_sdk` v3.6.0，支持 macOS（Apple Silicon / Intel）与 Windows（`x64` / `arm64`）宿主。

## 官方示例仓库（独立维护）

为保持 SDK 体积精简、示例持续更新，官方示例不再打入 SDK 压缩包，全部统一维护在独立仓库：

> **https://github.com/3egirlsdream/Mac-Explorer-Plugins**（含 20 款完整可运行的官方与社区 Wasm 插件，覆盖入门模板 `wasm-simple-plugin`、A2UI 交互弹窗 `image-compare`、A2UI 三栏工作区与受控命令行 `svn-workspace`、托管后台进程多项目启动器 `dev-launcher` 等）

### 五分钟开始

```sh
# 1. 克隆官方示例与插件合集仓库
git clone https://github.com/3egirlsdream/Mac-Explorer-Plugins.git
cd Mac-Explorer-Plugins

# 2. 拉取并配置官方 SDK（含 Rust Guest SDK 与 NativeAOT mexplug-pack）
./scripts/setup-sdk.sh

# 3. 运行本机单元测试并打包任意示例插件
cargo test --workspace
./scripts/build-plugin.sh wasm-simple-plugin
```

在 Mac Explorer 的 **设置 → 插件 → 导入插件 (.mexplug)…** 中安装 `artifacts/` 下生成的 `.mexplug` 即可体验。

## 目录说明

- `sdk/rust/`：Rust Guest SDK Crate（`macexplorer_plugin_sdk` v3.6.0，含 `export_plugin!`、全部 Host API 含 `path.*` 与托管后台进程封装、A2UI 强类型 `ui::*` 构建器、`SurfacePatch` 与本机单测 `mock_host`）。
- `tools/mexplug-pack`：免 .NET 依赖的 NativeAOT 原生打包校验工具（macOS Universal，校验 `.wasm` 魔数、`allowedCommands` 白名单与禁 Shell 拦截、`contributions` 扩展点、自定义图标 `iconFile` 格式与 `< 50 KB` 限制，拒绝 Mach-O 与符号链接，输出 SHA-256）。
- `packages/` & `src/`：宿主契约 `MacExplorer.PluginSdk` 与 `mexplug-pack` 源码（如需在 Linux/Windows 自行编译或宿主集成可使用）。
- `API.md`：完整清单格式、权限、A2UI 声明式 UI、受控命令行、四大宿主扩展点与发布说明。

## 许可

SDK 及打包工具采用 MIT 许可；第三方依赖保留各自许可证，见 `THIRD-PARTY-NOTICES.md`。
