<p align="center"><strong>简体中文</strong> · <a href="README.en.md">English</a></p>

<p align="center">
  <img src="Assets/appicon.svg" width="112" alt="Mac Explorer 图标">
</p>

<h1 align="center">Mac Explorer</h1>
<p align="center">为 macOS 打造的原生文件资源管理器——分屏浏览、五种视图、全局搜索、思维导图预览、ZIP 直编、Git 工作台与跨设备快传，一个窗口搞定。</p>

<p align="center">
  <a href="https://github.com/3egirlsdream/Mac-Explorer/releases/latest"><img src="https://img.shields.io/github/v/release/3egirlsdream/Mac-Explorer?color=3b82f6&label=Download" alt="最新版本"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/3egirlsdream/Mac-Explorer?color=2f9e64" alt="许可证"></a>
  <img src="https://img.shields.io/badge/macOS-14%2B-8b94a3" alt="macOS 14 或更新版本">
  <img src="https://img.shields.io/badge/Apple%20Silicon%20%26%20Intel-supported-8b94a3" alt="支持 Apple Silicon 与 Intel">
</p>

<p align="center">
  <a href="https://macexplorer.top/">官网</a> ·
  <a href="https://macexplorer.top/developers/">插件市场</a> ·
  <a href="https://github.com/3egirlsdream/Mac-Explorer/releases/latest">下载</a> ·
  <a href="CHANGELOG.md">更新日志</a> ·
  <a href="https://macexplorer.top/privacy/">隐私政策</a> ·
  <a href="https://github.com/3egirlsdream/Mac-Explorer/issues">反馈</a>
</p>

觉得系统自带的 Finder 不够顺手？Mac Explorer 采用原生编译（NativeAOT），把多栏分屏、全局搜索、原地预览、批量整理、压缩包编辑、Git 工作台和跨设备快传统一到一个轻快克制的窗口里。它是完全独立的应用，**不会修改或替换系统 Finder**，随时可以放心试用。

![Mac Explorer 工作区：彩色页签工作组、可展开多层目录树的侧栏与左右分屏（左侧列表视图、右侧图标网格视图与 48px 图标栏）](.github/assets/readme-workspace.png)

<p align="center"><sub>页签工作组与左右分屏：左侧列表配可展开侧栏目录树，右侧图标网格配 48px 极简图标栏，并支持拖动调整窗格比例。</sub></p>

## 实测对比 Finder

光说快不算数，以下是 Mac Explorer 2.0.3 与 macOS Finder 的 8 项实测对比（Apple M5 · 32GB）；自 2.0.17 起进一步切换为 NativeAOT 原生编译，启动速度与内存回收持续优化：

- **大目录秒开**：1 千文件 0.10s（Finder 0.93s），10 万文件 0.59s（Finder 1.69s）。
- **空格预览更快**：12MP JPEG 仅 0.09s、20 页 PDF 仅 0.07s（Finder 约 0.5–0.6s）。
- **更省内存**：整理任务结束后主进程物理内存 727 MiB，几乎只有 Finder（1,279 MiB）的一半。

![Mac Explorer 2.0.3 与 Finder 实测总览：三种目录规模的打开耗时、JPEG 和 PDF 的预览耗时、图片整理步骤和窗口进出次数，以及主进程内存](.github/assets/readme-finder-benchmark.png)

## 主要功能

### 1. 一窗多目录：五种视图、自由分屏与重做侧栏

![分栏视图（Miller Columns）：逐级横向展开文件夹，并在最右侧即时查看 Markdown 预览与完整文件信息](.github/assets/readme-columns.webp)

<p align="center"><sub>五种视图一键切换：全新分栏视图支持多级目录横向浏览与右侧实时预览。</sub></p>

- **五种视图与自定义显示列**：在**列表、图标网格、树形展开、分栏（Miller Columns）与画廊**五种视图间无缝切换。列表与树形视图可在工具栏「更多」弹层中随时勾选显示列（修改日期、大小、种类）并自由拖动列宽，搭配双列排序／分组弹窗、多列筛选和键盘首字母定位，大目录也能迅速锁住目标。
- **可调比例的多栏分屏与工作组**：支持双栏到四栏及主次分屏，**直接拖动窗格缝隙即可调整比例**，并按工作组与布局自动记住。搭配顶部彩色页签组或可悬停展开的**垂直页签栏**，把整套项目布局存为预设，下次一键恢复。
- **重做的树形侧栏与 48px 图标栏**：固定文件夹可直接在侧栏展开为**多层目录树**，自定义分组支持拖拽排序并记住顺序；任意窗口尺寸下都可一键收起为 **48px 极简图标栏**，展开时可拖动右缘自由调宽。
- **工作台、嵌套收藏夹与磁盘管理**：在工作台一眼看到磁盘容量、工作组、常用目录与最近文件；通过独立大纲弹窗管理多级**嵌套收藏夹**、标签与星级，不用挪动原文件即可归类。右侧信息面板可看照片拍摄参数、一键算 SHA-256，侧栏直达**磁盘管理**查看挂载卷并一键弹出。

### 2. 找得快、看得清：全局搜索与交互式空格预览

![全局快速搜索面板：输入关键词搜索文件，并在右侧即时渲染 Markdown 内容预览](.github/assets/readme-search.webp)

<p align="center"><sub>按 <code>⌘ K</code> 唤出全局搜索（再按一次即可关闭），选中结果在右侧即时预览，不用先打开外部应用。</sub></p>

- **按 `⌘ K` 搜名字，也搜内容**：不仅查文件名，还能直接搜 PDF 正文和图片里的 OCR 文字；右侧固定预览区实时展示内容，一键跳回所在文件夹，搜索索引断点续扫减少重复扫描。
- **本机照片识别**：按人物、画面文字、场景分类、拍摄时间和地点翻找照片，也能为人物分组命名，所有分析均在你的 Mac 本地完成。
- **按 `Space` 原地预览（含思维导图）**：不用切出一堆软件，原地查看图片、PDF、办公文档、原生视频，直接点进文件夹与压缩包浏览；支持交互式查看 **XMind、FreeMind／Freeplane、OPML、MindManager 与 ProcessOn 思维导图**（缩放、拖动、折叠分支、切工作表，亿图脑图支持缩略图预览），内置 Markdown 边写边看与代码双栏 Diff。

### 3. 整理不折腾：批量重命名、ZIP 直编与格式转换

![批量重命名工作台：左侧悬浮规则卡片自由叠加规则序列，右侧逐项高亮对比新旧文件名](.github/assets/readme-batch-rename.webp)

<p align="center"><sub>批量重命名工作台：左侧自由组合规则序列，改之前逐行高亮看清变化，支持预设与整批撤销。</sub></p>

- **批量重命名工作台**：跨目录多选文件统一改名，自由叠加替换、正则、编号、日期、大小写、清理和模板规则；改前自动检测重名冲突、可保存预设，改完不满意可整批撤销。
- **压缩包像文件夹一样逛，ZIP 还能直接改**：双击直接查看 ZIP、TAR、7Z 等归档内容并按需单独提取，支持加密 ZIP、TAR.GZ 和 TAR.BZ2 打包及智能解压（解压到同名目录后可自动打开结果）；**本地未加密 ZIP 还支持包内直接新建、复制、粘贴、拖放、删除与编辑文本／Markdown**，保存后自动流式写回原包。
- **右键直接转格式**：把 Markdown、文本或 Word 一键转成 PDF / Word；把 SVG、WebP、ICO、ICNS 批量转成 PNG / JPG 并指定尺寸。
- **可控的后台任务与粘贴定位**：复制、移动、删除和解压统一在独立进度窗与状态栏紧凑任务面板中运行，支持暂停、继续和撤销；遇到同名文件并排对比大小与修改时间，粘贴完成后自动选中并定位成功项目。

### 4. 开发与远程：全新 Git 工作台、服务器与跨设备快传

![Git 工作台：左侧多仓库管理与变更角标，中间暂存与提交区，右侧双栏与统一视图代码差异对比](.github/assets/readme-git-workspace.webp)

<p align="center"><sub>全新 Git 工作台：多仓库集中管理、一键暂存提交与拉取推送，差异支持双栏与统一视图切换。</sub></p>

- **独立 Git 工作台**：按 `⌘ Shift G` 或从侧栏直达，集中查看多个本地仓库的变更与提交历史，支持暂存、提交、拉取、推送和刷新；差异支持**双栏与统一视图**切换，并拥有独立快捷键（不干扰文件操作）。普通目录列表中同样保留 Git 状态标记与右键 Diff。
- **本地远程一套操作**：内置 SFTP 客户端（支持密码、私钥和指纹核对），远程文件用本地软件编辑保存后会自动回传；支持通过 macOS 系统挂载 SMB 与 WebDAV，并自动发现局域网服务器。
- **LocalSend 直连快传与 AirDrop**：右键通过 **LocalSend** 输入目标 IP 和端口直连发送文件或文件夹；需要接收时在「设置 → 传输与集成」打开独立接收窗口查看本机 IP 与端口，关闭即停止监听，空闲时零后台扫描。苹果设备间同样支持 **AirDrop**。

<p align="center">
  <img src=".github/assets/readme-localsend.webp" width="760" alt="LocalSend 局域网直连：左侧通过 IP 和端口发送，右侧按需开启接收窗口查看本机 IP 和端口">
</p>

<p align="center"><sub>LocalSend 局域网直连：发件输入对方 IP 与端口，收件按需开启窗口、关窗即停，零后台扫描。</sub></p>

- **菜单栏文件速递与暂存区**：不打开主窗口也能从顶部菜单栏直达下载、桌面和常用目录；把散落各处的文件先拖进**暂存区**集中预览，再直接拖给聊天软件、邮件或网页上传，关掉主窗口照样能用。

<p align="center">
  <img src=".github/assets/readme-delivery-zh.webp" width="560" alt="菜单栏文件速递与暂存区：集中浏览暂存项目、下载与桌面">
</p>

<p align="center"><sub>菜单栏文件速递与暂存区：随时拉出常用目录，把零散文件攒在一起直接拖走。</sub></p>

### 5. Copilot 文件助手

- **用大白话操作文件**：直接描述需求，让 Copilot 帮你组合条件找文件、查元数据、整理选区、生成批量重命名规则、转换格式，或总结指定文档；支持把文件／文件夹路径直接拖进对话框，也能用内置或自定义技能复用常见流程。
- **动手前先等你确认**：无论是修改本地文件，还是把文件正文发送给大模型，都会先展示计划由你确认；重命名建议也可以直接送到批量重命名工作台继续微调。
- 在 **设置 → Copilot** 填入兼容 OpenAI 的 API 地址、模型名和 API Key 即可开启（默认关闭，使用你自己的模型服务）。

### 6. 按你的审美定制：背景主题、页签化设置与快捷键

![五个使用不同背景主题的新版 Mac Explorer 窗口叠放，最前方展示磨砂玻璃侧栏、五视图工具栏与右侧信息面板](.github/assets/readme-themes.webp)

<p align="center"><sub>九款内置背景主题搭配浅深色磨砂玻璃，侧栏、文件列表与信息面板视觉浑然一体。</sub></p>

![页签化设置：设置页直接作为主窗口页签打开，采用悬浮圆角导航栏与无边框轻阴影分组卡片](.github/assets/readme-settings.webp)

<p align="center"><sub>页签化设置：打开设置不再另弹遮挡窗，与主题磨砂背景无缝衔接，风格紧凑克制。</sub></p>

- **背景主题与文件夹样式**：在 **设置 → 外观** 开启 **更多主题**，挑选九款可独立配色的内置图案或导入自己的壁纸，自由调节透明度；文件夹支持默认、磨砂、拟物样式，还能直接用里面的照片当封面。
- **页签化设置与一键诊断反馈**：设置直接作为主窗口页签打开并单实例复用；「关于与更新」内置可折叠诊断反馈，支持路径脱敏与附加最近日志后直接带正文跳转 GitHub Issue。
- **多语言、快捷键、插件与自定义脚本**：内置简体中文、繁体中文、英文和法语；所有常用操作与 Git 工作台快捷键均可自由改键并检查冲突，长按 `⌘` 随时浮出快捷键提示。支持 **API v3 Wasm 插件系统**（全架构通用、免签名公证），双渠道均内置文件转换并支持本地导入 `.mexplug`；官网版还接入 [插件市场 / 开放平台](https://macexplorer.top/developers/)（[开发文档](https://macexplorer.top/developers/docs) · [SDK](https://macexplorer.top/developers/sdk) · [开发者中心](https://macexplorer.top/developers/console)）与工作台自定义脚本命令。

## 安装与版本区别

需要 **macOS 14 或更新版本**，支持 **Apple Silicon 与 Intel**。安装包采用 NativeAOT 原生编译并内置运行环境，下载即用，无需额外安装 .NET。

1. 打开 [最新发布页](https://github.com/3egirlsdream/Mac-Explorer/releases/latest)。
2. 按你的 Mac 芯片下载 Apple Silicon DMG（`macos`）或 Intel DMG（`macos-intel`）（发布页也会按需提供 ZIP 包）。
3. 打开 DMG，将 **Mac Explorer** 拖进 **Applications（应用程序）** 即可启动。

> 本文介绍当前源码包含的功能，已发布版本的具体变化以 [更新日志](CHANGELOG.md) 为准。

| 项目 | 官网版（开源免费） | App Store 版 |
| --- | --- | --- |
| 文件访问 | 使用 macOS 文件权限 | 通过系统选择器授权目录，可在设置中管理 |
| 应用更新 | 应用内检查并下载更新 | 通过 App Store 自动更新 |
| 插件、转换与脚本 | 插件市场（Wasm API v3）、本地导入 `.mexplug`、内置文件转换、自定义脚本与终端操作 | 内置文件转换与本地导入 `.mexplug`（共用 Wasm 沙盒） |
| Git 状态与工作台 | 使用系统安装的 Git | 仅在 Git 与仓库处于授权范围内时可用，部分配置受限 |

## 常用快捷键

| 快捷键 | 说明 |
| --- | --- |
| `⌘ T` / `⌘ W` | 新建／关闭标签页 |
| `Control Tab` / `Control Shift Tab` | 下一个／上一个标签页 |
| `⌘ L` | 聚焦路径栏 |
| `⌘ F` | 在当前目录搜索 |
| `⌘ K` / `⌘ Shift F` | 打开／关闭全局搜索 |
| `⌘ Shift G` | 打开 Git 工作台 |
| `⌘ Shift R` | 打开批量重命名工作台 |
| `Space` | 空格预览选中的文件、文件夹、压缩包或思维导图 |
| `Esc` | 关闭预览或弹出面板 |
| `⌘ Z` | 撤销最近的文件操作 |
| 长按 `⌘` | 显示快捷键提示（需在设置中开启） |

所有常用操作都可以在 **设置 → 快捷键** 中按习惯重新绑定。

## 隐私与安全

文件索引、标签、评分、设置、图片识别结果和 Copilot 会话记录都保存在你的 Mac 本机，图片分析完全在本地完成。只有当你主动使用可选的照片地点解析、自己配置的 AI 服务、远程服务器或 LocalSend 时，才会连接对应服务或选定设备。

Copilot 在分享文件信息、发送正文或修改文件前都会先请求你的确认。需要透明说明的是：本地保存的 Copilot API Key、SFTP 密码与私钥口令当前存储在应用本地数据库中，未做额外加密。完整说明见 [隐私政策](https://macexplorer.top/privacy/)。

## 开发与反馈

想自己编译、打包或公证，请查看 [构建文档](doc/BUILD.md)；运行隔离测试请参考 [测试说明](AGENTS.md#自动测试)。如果遇到 Bug 或有好点子，欢迎到 [GitHub Issues](https://github.com/3egirlsdream/Mac-Explorer/issues) 提反馈（也可以直接在应用的 **设置 → 关于与更新** 生成脱敏诊断报告一键提交）。

**QQ 交流群 `1106162306`**

<img src=".github/assets/readme-qq-group.png" width="240" alt="Mac Explorer QQ 交流群二维码">

## 许可证

Mac Explorer 使用 [GNU GPL v3.0 或更新版本](LICENSE) 协议开源。第三方许可声明汇总在 [ThirdParty/Notices](ThirdParty/Notices/README.md)。
