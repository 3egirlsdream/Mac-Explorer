<p align="center"><a href="README.md">简体中文</a> · <strong>English</strong></p>

<p align="center">
  <img src="Assets/appicon.svg" width="112" alt="Mac Explorer icon">
</p>

<h1 align="center">Mac Explorer</h1>
<p align="center">A native file workspace for macOS — split panes, five views, global search, mind map previews, direct ZIP editing, Git Workbench, and fast LAN sharing in one window.</p>

<p align="center">
  <a href="https://github.com/3egirlsdream/Mac-Explorer/releases/latest"><img src="https://img.shields.io/github/v/release/3egirlsdream/Mac-Explorer?color=3b82f6&label=Download" alt="Latest release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/3egirlsdream/Mac-Explorer?color=2f9e64" alt="License"></a>
  <img src="https://img.shields.io/badge/macOS-14%2B-8b94a3" alt="macOS 14 or later">
  <img src="https://img.shields.io/badge/Apple%20Silicon%20%26%20Intel-supported-8b94a3" alt="Apple Silicon and Intel">
</p>

<p align="center">
  <a href="https://macexplorer.top/">Website</a> ·
  <a href="https://macexplorer.top/developers/">Plugins</a> ·
  <a href="https://github.com/3egirlsdream/Mac-Explorer/releases/latest">Download</a> ·
  <a href="CHANGELOG.md">Changelog</a> ·
  <a href="https://macexplorer.top/privacy/">Privacy</a> ·
  <a href="https://github.com/3egirlsdream/Mac-Explorer/issues">Feedback</a>
</p>

Finding Finder a bit cramped? Built with NativeAOT for fast startup and low memory use, Mac Explorer brings split panes, Miller Columns, instant previews, full-text and image OCR search, batch renaming, direct ZIP editing, a dedicated Git Workbench, and LAN/remote transfers into a single macOS workspace. It is a standalone app that **never modifies or replaces Finder**, so you can try it alongside Finder without affecting your files.

![Mac Explorer workspace showing colored tab groups, redesigned sidebar with expandable folder tree, and split panes with list view on the left and icon grid with a 48px icon rail on the right](.github/assets/readme-workspace.png)

<p align="center"><sub>Tab groups and split panes: list view with an expandable sidebar folder tree on the left, icon grid with a 48px icon rail on the right, and draggable split ratios.</sub></p>

## Performance vs Finder

Measured across 8 everyday benchmarks comparing Mac Explorer 2.0.3 against macOS Finder (Apple M5 · 32 GB); starting in 2.0.17, Mac Explorer also compiles natively with NativeAOT for faster launches and cleaner memory reclamation:

- **Faster on large folders**: 0.10 s for 1,000 files (Finder: 0.93 s), and 0.59 s for 100,000 files (Finder: 1.69 s).
- **Near-instant Space preview**: 0.09 s for a 12 MP JPEG and 0.07 s for a 20-page PDF (Finder: ~0.5–0.6 s).
- **Lower memory footprint**: 727 MiB physical footprint after organizing tasks, nearly half of Finder's 1,279 MiB.

![Benchmark overview comparing Mac Explorer 2.0.3 and Finder across folder open times, JPEG and PDF preview times, photo organization steps, and memory footprint](.github/assets/readme-finder-benchmark.png)

## Features

### 1. Multi-Folder Workspace: Five Views, Split Panes & Redesigned Sidebar

![Miller Columns view drilling across nested folders with live Markdown preview and file metadata on the right](.github/assets/readme-columns.webp)

<p align="center"><sub>Switch smoothly between five views — including Miller Columns with inline preview and metadata on the right.</sub></p>

- **Five views & customizable columns**: Switch between **list, icon grid, tree list, Miller Columns, and gallery** views. Toggle visible columns (date modified, size, kind) right from the toolbar's More popover, drag any column edge to resize, and narrow large folders quickly with the two-column sort/group popover, multi-column filters, and type-to-jump navigation.
- **Resizable split panes & tab groups**: Work across 2 to 4 panes (or a main-plus-side layout) and **drag the divider to adjust pane ratios** — remembered per tab group and layout. Pair with colored top tab groups or a hover-to-expand **vertical tab bar**, and save entire layouts as one-click presets.
- **Redesigned tree sidebar & 48px icon rail**: Expand pinned folders directly into a **multi-level directory tree**, drag to reorder custom groups, collapse the sidebar to a **48px icon rail** at any window size, or drag its right edge to adjust width.
- **Workbench, nested collections & disk management**: Start from a Workbench showing disks, tab groups, frequent folders, and recent files. Organize scattered items without moving source files using the outline **nested collection manager**, tags, and star ratings. Inspect camera EXIF and SHA-256 hashes in the info panel, and open Disk Management straight from the sidebar to check and eject mounted volumes.

### 2. Find Fast, See Clearly: Global Search & Interactive Preview

![Global quick search panel showing keyword search and live Markdown preview on the right](.github/assets/readme-search.webp)

<p align="center"><sub>Press <code>⌘ K</code> to open (or close) global search with live side-by-side preview — no need to launch another app first.</sub></p>

- **Search names and contents with `⌘ K`**: Find indexed filenames, PDF text, and OCR text inside images. Preview any selected result beside the list or jump straight to its folder; indexing resumes from previous progress to avoid redundant scans.
- **On-device photo analysis**: Browse photos by people, recognized text, scenes, dates, and places, and name people groups — all analyzed locally on your Mac.
- **Preview in place with `Space` (including mind maps)**: Inspect images, PDFs, Office documents, native video, folders, and nested archives without leaving the window. Interactively browse **XMind, FreeMind/Freeplane, OPML, MindManager, and ProcessOn mind maps** (zoom, pan, fold branches, switch sheets; thumbnail previews for EdrawMind), edit Markdown with live rendering, and compare code with side-by-side diffs.

### 3. Clean Up Effortlessly: Batch Rename, Direct ZIP Editing & Conversion

![Batch rename workbench showing the floating rule card sequence on the left and highlighted before/after filenames on the right](.github/assets/readme-batch-rename.webp)

<p align="center"><sub>Batch rename workbench: stack rules in the left card, inspect every highlighted diff before applying, save presets, or undo an entire batch.</sub></p>

- **Batch rename workbench**: Rename local files and folders across directories by combining replace, regex, numbering, date, case, cleanup, and template rules. Preview every diff, catch name conflicts upfront, save presets, and undo an entire batch if needed.
- **Browse archives like folders — and edit ZIPs in place**: Double-click ZIP, TAR, or 7Z archives to inspect contents and extract individual files, or create password-protected ZIP, TAR.GZ, and TAR.BZ2 archives with smart extraction (optionally opening the extracted folder automatically). **Unencrypted local ZIP archives also support creating, copying, pasting, dragging, deleting, and editing text/Markdown files directly inside the archive**, streaming changes back safely on save.
- **Right-click file conversion**: Convert Markdown, text, or Word documents to PDF or Word, and batch-convert SVG, WebP, ICO, or ICNS images to PNG or JPG at custom sizes.
- **Controllable background tasks & post-paste focus**: Copies, moves, deletions, and extractions run in a dedicated progress window and compact status-bar task popover with pause, resume, and undo. Resolve name collisions side by side and automatically select and reveal pasted items when finished.

### 4. Dev & Remote: Git Workbench, Servers & Cross-Device Sharing

![Git Workbench showing managed repositories on the left, staged and unstaged changes with commit controls in the middle, and side-by-side diff on the right](.github/assets/readme-git-workspace.webp)

<p align="center"><sub>Dedicated Git Workbench: manage multiple repositories, stage, commit, pull, and push with side-by-side or unified diffs.</sub></p>

- **Dedicated Git Workbench**: Press `⌘ Shift G` or open from the sidebar to track multiple local repositories, browse working-tree changes and commit history, and stage, commit, pull, push, or refresh in one place. Toggle between **side-by-side and unified diff views** with dedicated workbench shortcuts that never clash with file commands. Folder lists continue to show inline Git badges and context-menu diffs.
- **Local and remote in one place**: Built-in SFTP client (password, private key, and fingerprint verification) that automatically uploads changes when you edit a remote file locally, plus macOS-mounted SMB and WebDAV with LAN server discovery.
- **Direct LocalSend & AirDrop**: Send files and folders via **LocalSend** by entering the recipient's IP address and port. To receive, open the on-demand receiving window under Settings → Transfer & Integration to display your local IP and port — closing it stops listening immediately, with zero background network scanning. Share between Apple devices via **AirDrop** as well.

<p align="center">
  <img src=".github/assets/readme-localsend.webp" width="760" alt="LocalSend direct IP transfer: enter target IP and port on the left, and open the on-demand receiving window on the right">
</p>

<p align="center"><sub>Direct LocalSend transfer: connect by IP and port to send, and open the receiving window only when needed.</sub></p>

- **Menu bar File Delivery & Staging**: Pull down Downloads, Desktop, or custom folders from the macOS menu bar even when the main window is closed. Drop scattered files into **Staging** to preview them together and drag them out to chat, email, or web uploads.

<p align="center">
  <img src=".github/assets/readme-delivery-en.webp" width="560" alt="Menu bar File Delivery and Staging panel showing staged files, Downloads, and Desktop">
</p>

<p align="center"><sub>Menu bar File Delivery & Staging: keep downloads, desktop, and staged files one click away.</sub></p>

### 5. Copilot File Assistant

- **Work with files in plain language**: Ask Copilot to find files by combining metadata/OCR/tag criteria, organize selections, draft batch-rename rules, convert formats, or summarize approved documents. Attach file or folder paths directly and reuse workflows with built-in or custom skills.
- **Always asks before acting**: Before changing files or sending document contents to a model, Copilot shows its plan for your approval. Rename proposals can also open straight in the batch-rename workbench for fine-tuning.
- Turn it on in **Settings → Copilot** using your own OpenAI-compatible API endpoint, model name, and API key (disabled by default).

### 6. Make It Yours: Themes, Tabbed Settings & Shortcuts

![Five Mac Explorer windows in different built-in background themes, showing the redesigned frosted sidebar, five-view toolbar, and info panel](.github/assets/readme-themes.webp)

<p align="center"><sub>Nine built-in background themes with light and dark frosted glass across the sidebar, file list, and info panel.</sub></p>

![Tabbed Settings inside the main window with a floating rounded navigation rail and borderless frosted setting cards](.github/assets/readme-settings.webp)

<p align="center"><sub>Tabbed Settings: opens cleanly as a main-window tab that blends naturally with your active background theme.</sub></p>

- **Themes & folder styles**: Enable **More themes** under **Settings → Appearance** to pick from nine tintable patterns or your own wallpaper with adjustable opacity, paired with light/dark frosted glass and Default, Frosted, Skeuomorphic, or photo-cover folders.
- **Tabbed Settings & one-click diagnostics**: Settings opens directly as a reusable main-window tab. **About & Updates** includes a collapsible diagnostic report builder that redacts local paths and optionally attaches recent logs before opening a prefilled GitHub Issue.
- **Localization, shortcuts, plugins & custom scripts**: Available in English, Simplified Chinese, Traditional Chinese, and French. Customize file and Git Workbench shortcuts with conflict checks and hold `⌘` for an on-screen cheat sheet. Supports **API v3 Wasm plugins** (universal, no Apple notarization required); both editions include built-in file conversion and local `.mexplug` import, while the website edition also integrates the [Plugin Marketplace / Open Platform](https://macexplorer.top/developers/) ([Docs](https://macexplorer.top/developers/docs) · [SDK](https://macexplorer.top/developers/sdk) · [Console](https://macexplorer.top/developers/console)) and custom Workbench scripts.

## Installation & Editions

Requires **macOS 14 or later** on **Apple Silicon or Intel**. Downloads are natively compiled with NativeAOT and bundle the runtime — no separate .NET installation is required.

1. Open the [latest release](https://github.com/3egirlsdream/Mac-Explorer/releases/latest).
2. Download the Apple Silicon DMG (`macos`) or Intel DMG (`macos-intel`) for your Mac (ZIP builds are also listed when available).
3. Open the DMG and drag **Mac Explorer** into **Applications**.

> This overview reflects the current source code. See the [changelog](CHANGELOG.md) for what is included in each published release.

| Area | Website edition (Free & Open Source) | App Store edition |
| --- | --- | --- |
| File access | Standard macOS file permissions | Authorize folders via the system picker; manage in Settings |
| Updates | In-app update checks and downloads | Managed through the App Store |
| Plugins, conversion & scripts | Plugin Marketplace (Wasm API v3), local `.mexplug` import, built-in conversion, custom scripts, and terminal actions | Built-in file conversion and local `.mexplug` import (shared Wasm sandbox) |
| Git status & workbench | Uses your installed system Git | Available when Git and the repository are within authorized scope; some setups unsupported |

## Default Shortcuts

| Shortcut | Action |
| --- | --- |
| `⌘ T` / `⌘ W` | New / close tab |
| `Control Tab` / `Control Shift Tab` | Next / previous tab |
| `⌘ L` | Focus the path bar |
| `⌘ F` | Search in the active folder |
| `⌘ K` / `⌘ Shift F` | Toggle global search |
| `⌘ Shift G` | Open Git Workbench |
| `⌘ Shift R` | Open Batch Rename Workbench |
| `Space` | Preview the selected file, folder, archive, or mind map |
| `Esc` | Close a preview or popup |
| `⌘ Z` | Undo a supported file operation |
| Hold `⌘` | Show shortcut hints (when enabled) |

Rebind supported commands anytime in **Settings → Shortcuts**.

## Privacy & Security

File indexes, tags, ratings, settings, image analysis results, and Copilot history stay local on your Mac, and image recognition runs on-device. External connections are only made when you opt into photo place-name lookup, configure your own AI provider, connect to a remote server, or transfer files with LocalSend.

Copilot asks for confirmation before sharing file details, sending file contents, or modifying files. For full transparency: saved Copilot API keys, SFTP passwords, and private-key passphrases are currently stored in the local application database without additional encryption. See the [privacy policy](https://macexplorer.top/privacy/) for full details.

## Development & Feedback

See the [build guide](doc/BUILD.md) for compiling, packaging, signing, and notarization, and [testing instructions](AGENTS.md#自动测试) for isolated app tests. To report a bug or suggest a feature, open a [GitHub Issue](https://github.com/3egirlsdream/Mac-Explorer/issues) (or generate a path-redacted diagnostic report straight from **Settings → About & Updates**).

**QQ group `1106162306`**

<img src=".github/assets/readme-qq-group.png" width="240" alt="QR code for the Mac Explorer QQ group">

## License

Mac Explorer is licensed under [GNU GPL v3.0 or later](LICENSE). Third-party notices are listed in [ThirdParty/Notices](ThirdParty/Notices/README.md).
