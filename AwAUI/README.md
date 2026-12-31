# Mac Explorer — AwAUI 0.3.32 Port

Independent pixel-matched AwAUI (`0.3.32`, Metal GPU backend) + `AwAUI.Arc.*` (`0.3.11`) implementation of Mac Explorer / FKFinder reusing the original C# business layer and maintaining full API v4 / A2UI v2 Wasm plugin compatibility. Follows the official [AwAUI Avalonia Migration Guide](https://awaui.com/docs/migrating-from-avalonia).

## Architecture
- **Reused verbatim (400+ C# files via MSBuild `<Compile Include="../..." />`)**:
  - `Models/`, `Collections/`, `Serialization/`, `Indexing/`, `Copilot/`, `ViewModels/`, `Performance/`, `Platforms/Shared/`, `Platforms/Abstractions/`
  - `Services/` (incl. `DirectoryChangeNotifier`, `FolderPhotoCoverService`, `PluginIconOptimizer`, `PluginHostUiBridge`, `WeakBitmapCache`, `BoundedImageDecoder`, `PluginManager`, `WasmPluginSession`, `PluginHostApiDispatcher`, `PluginContributionCoordinator`, `PluginCommandExecutor`, `ArchiveService`, `BatchRenameService`, `LocalSendService`, `GitWorkspaceService`, `HomeWorkspaceService`, `FileDeliveryService`, `FeatureAccessService`)
  - `Platforms/MacCatalyst/Services/` & `Platforms/MacOS/` P/Invoke helpers
  - `Assets/Icons.cs`, `NewItemIcons.cs`, `FileListHeaderIcons.cs`, `MenuTwoToneIcons.cs`
  - `Controls/PluginUi/{PluginIconCatalog,PluginDataModel,PluginSafeExpression,PluginFormSurfaceAdapter,PluginPanelSurfaceAdapter,PluginResultSurfaceAdapter}.cs`
  - Project references: `Plugins/SDK/MacExplorer.PluginSdk.csproj`, `Plugins/FileConversion/MacExplorer.FileConversion.Plugin.csproj`

- **AwAUI UI layer (pure C# `AwAUI.UI.Component` + CSS `AppStyleSheets` + GPU `DrawingSurface`)**:
  - `Compat/`: shim bridging `Dispatcher` (FIFO pre-attach queue), `Bitmap`, `Geometry`, `StorageProvider`, `Window`, `MainWindow`, `AppToast`, `FrostedFolderControl`, and modal dialog classes.
  - `Styles/ThemeStylesheet.cs`: exact Light, Dark, and Themed Glass Backdrop CSS design tokens, shadows, `@keyframes` animations, and `@media (prefers-reduced-motion: reduce)` overrides.
  - `Controls/`:
    - `MotionHelpers` (`EaseOutCubic`/`EaseOutBack`/`LerpRect`), `AwBackdropGlassSurface` (`DrawingContext.DrawBackdrop`), `AwAnimatedProgressBar` & `AwAnimatedProgressRing` (`#3778F5` → `#13AFC4`)
    - `ChromiumTabStripSurface` (GPU concave fillets, `TabGroupInfo` collapsible colored pills & underlines, pinned tabs, drag-reorder, dynamic dark/light repaint)
    - `VerticalTabBar` (tab groups, pin indicators, horizontal/vertical toggle, green update capsule)
    - `WorkspacePaneGrid` + `PaneLayoutPopupView` (1/2/3/4 split panes, miniature 5-layout preview popup, active shadow + dark rim, 15% inactive overlay, 24px transparent interactive drag splitters with persistent ratios)
    - `PortfolioHoverMotion` + `FastFileListView` (List / Tree / Standard Grid / CompactCard / Waterfall, density levels, collapsible `GroupSelector` headers, marquee rubber-band selection, type-ahead jump, `F2` rename, live column visibility, keyboard navigation)
    - `MillerColumnsView` (3-level hierarchy, draggable resize handles, `Alt`-drag sync, 18px `ThumbnailShadow` thumbnails, embedded borderless `InfoPanelView`)
    - `FileGalleryView` (hero fit/zoom toggle, floating chevrons, metadata strip, keyboard nav, thumbnail filmstrip)
    - `HomeFolderTransitionView` (Launchpad-style 320ms/240ms glass expand/collapse sheet)
    - `FrostedFolderRenderer` (SkiaSharp 5-palette frosted glass folder covers)
    - `AwContextMenuView`, `AwDocumentPreviewHost` (native macOS PDFKit/WKWebView `NSView`), `ToastOverlay` / `ToastManager`
    - `PluginUi/{PluginSurfaceRenderer,PluginCompareCanvas,PluginLiveCanvas,PluginPagedPreviewView}` (AOT-safe A2UI v2 renderer with exact Avalonia `Grid` `Auto,*` & row/col placement, `Dock` top/bottom/left/right/fill, `split_pane` `sizes`/`minSizes`, scoped `repeat`/`list`/`table` bindings, `visible` expressions, wrapped segmented bars, `diff_viewer`, `canvas`, `compare_slider`)
  - `Views/`:
    - `MainShellView`, `HomeDashboardView` (search hero, module popover, real disks & workgroups, frequent dirs w/ Git branch pill, recent files w/ hover actions, collections & tags, script commands), `InfoPanelView` (EXIF/XMP badge + tags)
    - `GitWorkspaceView` (multi-repo sidebar, Fetch/Pull/Push, Staged/Unstaged, commit composer, `AwA.Arc.DiffEditor` side-by-side/inline diff, commit history)
    - `DiskManagementView` (floating rail + compact detail groups + eject), `NetworkView` (saved servers + live LAN mDNS hosts + new connection dialog), `AiSearchView` (real OCR tags + search)
    - `CopilotPanelView` (`CopilotStore` sessions, `AwA.Arc.Markdown` dark/light bubbles, thinking/tool cards, attachment chips, model status), `TaskOverlayPanelView` (emergence animation + live tasks), `GlobalSearchOverlayView` (`⌘K` Spotlight palette via `OmniboxService`)
    - `MarkdownEditorView` (`AwA.Arc.CodeEditor` + `AwA.Arc.Markdown` live split preview, 4-group toolbar, dirty blue dot, search, Cmd+S)
    - `SuperPreviewView` (floating `PreviewActionBar`, PDFKit, `AwA.Arc.Markdown`, `MindMapPreviewView`, images, code/text, `PluginPagedPreviewView` hook)
    - `AwSettingsView` (all 10 sections incl. live Glass Backdrop toggle, 5-palette rendered `FrostedFolderRenderer` PNG picker, `DirectoryDefaultsSettings`, Shortcuts, Open With, LocalSend, Copilot, `.mexplug` import, AI, About `AwA.Arc.QrCode` + collapsible diagnostics)
    - `SubscriptionView`, `FileDeliveryView`, `AwPluginSurfaceView`
    - `Dialogs/{ModalHost,CoreDialogs,PluginDialogs}` (`AwModalHost`, `ConfirmDialog`, `AwFileConflictResolver`, `PasswordDialog`, `SmbCredentialDialog`, `SftpHostKeyConsent`, `GitDiffDialog`, `GitHistoryDialog`, `ContentMatchDialog`, `RemoteConnectionDialog`, `HomeScriptCommandsDialog`, `LocalSendAddressDialog`, `LocalSendReceiveDialog`, colored-diff `BatchRenameDialog`, `CompressDialog`, `ConversionOptionsDialog`, `AwPluginSurfaceDialog`, Form/Result surface adapters)

## Build, Test & Signed NativeAOT `.app` Publish
```bash
export PATH="$HOME/.dotnet:$PATH"

# Debug & Release builds
dotnet build AwAUI/MacExplorer.AwAUI.csproj -c Debug
dotnet build AwAUI/MacExplorer.AwAUI.csproj -c Release

# Automated unit & plugin package compatibility tests (all 22 .mexplug packages)
dotnet test AwAUI/Tests/MacExplorer.AwAUI.Tests.csproj

# NativeAOT macOS arm64 .app bundle + Developer ID (AXBYDPHN88) signing via Tools/Distribution/sign-app.sh
dotnet publish AwAUI/MacExplorer.AwAUI.csproj -c Release -r osx-arm64 -p:PublishAot=true

# Verify signature & run smoke checks
APP="AwAUI/bin/Release/net10.0/osx-arm64/publish/MacExplorer.AwAUI.app"
codesign --verify --deep --strict "$APP"
"$APP/Contents/MacOS/MacExplorer.AwAUI" --di-smoke
AwAUI/bin/Debug/net10.0/osx-arm64/MacExplorer.AwAUI --smoke-capture /tmp/awaui_smoke
```

## Notes
- Original Avalonia project (`MacExplorer.csproj`) excludes `AwAUI/**` and builds/passes all 406 unit tests untouched.
- `AwAUI.Markup` generator (`0.3.32`) targets Roslyn `5.12` while `.NET 10.0.404` ships `5.9`, so this port uses pure C# `Component` + CSS `AppStyleSheets` (faster, AOT-friendly, zero generator dependency).
