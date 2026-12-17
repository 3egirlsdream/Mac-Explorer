# Mac Explorer Plugin SDK v3.3 实战问题与闭环记录

本文档记录在**严格基于 `macexplorer_plugin_sdk` 开发「图片重叠与拉帘对比」与「对标 Git 的 SVN 工作区」**过程中发现的所有 SDK 与宿主问题，以及在 **SDK v3.3.0** 中已完成的全部改进闭环。

---

## 一、已全部闭环修复的 9 项 SDK / 宿主问题

| # | 发现的问题 | v3.3 落地修复 |
| :-: | :--- | :--- |
| 1 | **Rust `PluginPreparation` 新增字段导致旧插件编译报错** | 新增 `PluginPreparation::with_surface` / `with_form` / `with_panel` 构造方法，并在示例与内置插件统一采用 `..Default::default()`。 |
| 2 | **常驻页签 Surface 不关闭时导出文件无法提交** | `PluginSurfaceView` 支持 `completed: false && result != null` 时同样走 `PluginOutputCommitter` 原子提交输出文件并刷新目录。 |
| 3 | **搜索输入框 `text_input` 每键触发 Wasm RPC** | `PluginSurfaceRenderer` 内置防抖并开放 `debounceMs`（默认 `220ms`，设为 `0` 可实时触发）。 |
| 4 | **`PatchData` 易误覆盖前端 UI 偏好状态** | SDK 新增 `SurfacePatch` 增量构包器（`.set(...)` / `.remove(...)` / `.status(...)` / `.toast(...)`），只更新变化字段。 |
| 5 | **弱类型 `PluginUiNode.props` 字符串键名易拼错** | SDK 新增 `macexplorer_plugin_sdk::ui` 强类型组件构造模块（`ui::split_pane`、`ui::diff_viewer`、`ui::slider`、`ui::image`、`ui::list` 等）及链式修饰方法（`.col()`、`.row()`、`.padding()`、`.debounce_ms()`、`.collapsible_groups()`）。 |
| 6 | **缺少一键打开当前插件配置弹窗的宿主动作** | 新增 `PluginHostAction::open_plugin_settings()`，宿主复用 `PluginFormDialog.ShowPluginSettingsAsync` 弹窗并在保存后自动触发 `"refresh"`。 |
| 7 | **右键菜单修改仓库状态后，已打开的工作区页签不会立刻联动刷新** | `PluginMenuInvokeResult` 新增 `notifySurfaceIds`，宿主通过 `PluginContributionCoordinator.SurfaceRefreshRequested` 广播立即刷新已打开的同插件 `PluginSurfaceView`。 |
| 8 | **变更列表不支持按状态分组折叠** | `list` 积木支持 `collapsibleGroups: true` 与每项 `group` 字段，宿主自动渲染紧凑可折叠分组头（如 SVN「冲突 / 已纳管变更 / 未纳管文件」）。 |
| 9 | **`cargo test` 无法模拟 `host::*` 完整流程** | Rust SDK 在非 `wasm32` 目标内置 `mock_host::with_mock(|op, req| ...)` 线程局部拦截器，开发者零依赖即可用纯 `cargo test` 完整单测 `process_exec`、`image_info`、`storage_get` 等事件流。 |

---

## 二、真机体验中发现并同步优化的宿主交互问题

1. **插件页签承载改为新开独立页签**：点击侧栏插件入口、右键跳转或命令以 `presentation: "tab"` 打开时，统一经 `MainWindow.OpenPluginSurfaceTabAsync` 新建页签（若同一路由已打开则直接切换聚焦），不再覆盖用户当前浏览的目录页签。
2. **图片对比拉帘竖线拖动卡顿延迟彻底消除**：
   - 将 `PluginVisualImage` 重构为直绘 `Control`，直接在 `Render` 中用 `DrawingContext.PushClip(Rect)` + `DrawImage` 绘制，并缓存棋盘 `DrawingBrush` 与 `PluginCurtainHandle` 的全部静态画笔/画刷（拖动时零 GC 分配、零布局重排）；
   - `PluginSurfaceRenderer` 订阅回调改为 `RunOnUi`（已在 UI 线程时同步执行，消除原来 `Dispatcher.UIThread.Post` 导致的 1 帧滞后）；
   - `compare_slider` 写回 `DataModel` 精度从 1% 粗粒度整数升级为 `0.1%` 亚像素平滑精度，彻底告别竖线拖尾与跳格。
