# AwAUI 0.3.32 & Arc 0.3.11 API Notes (Verified via Reflection)

- **Packages**:
  - `AwAUI.Desktop.App` `0.3.32` (pulls `AwAUI.Desktop`, `AwAUI.Desktop.macOS`, `AwAUI.MacOS`, `AwAUI.Rhi.Metal`, `AwAUI.UI`, `AwAUI.Controls`, `AwAUI.Css`, `AwAUI.Graphics`, `AwAUI.Imaging`, `AwAUI.Svg`, `AwAUI.Text`, `AwAUI.Layout`, `AwAUI.Scene`, `AwAUI.Render`, `AwAUI.Platform`, `AwAUI.Hosting`, `AwAUI.Foundation`)
  - `AwAUI.Markup` `0.3.32`, `AwAUI.Mvvm` `0.3.32`, `AwAUI.Svg` `0.3.32`, `AwAUI.Imaging` `0.3.32`, `AwAUI.Media.Desktop` `0.3.32`, `AwAUI.WebView.Desktop` `0.3.32`
  - `AwAUI.Arc.Editor.Controls` `0.3.11` (`AwA.Arc.Editor.Controls.dll`)
  - `AwAUI.Arc.Markdown` `0.3.11` (`AwA.Arc.Markdown.dll`)
  - `AwAUI.Arc.StreamMark` `0.3.11` (`AwA.Arc.StreamMark.dll`)
  - `AwAUI.Arc.Highlighting` `0.3.11`
  - `AwAUI.Arc.QrCode` `0.3.11` (`AwA.Arc.QrCode.dll`)

- **App Host & Lifecycle**:
  - `AwAUI.Desktop.AwAppBuilder.Create().UsePlatformDetect().UseGpuRenderer().UseClientSideWindowDecorations(true).RunApplication(app, args)`
  - `AwAUI.UI.Application`: `Current`, `Lifetime`, `Platform`, `WindowManager`, `Styles`, `MainWindowOptions`, `AddStyleSheet(StyleSheet)`, `RemoveStyleSheet(StyleSheet)`, `Initialize()`, `OnFrameworkInitializationCompleted()`, `ApplyMainWindowDefaults(WindowOptions)`, `OnExit(int)`
  - `AwAUI.UI.Window`: `Title`, `Content`, `Styles`, `Decorations`, `Backdrop`, `Owner`, `Show()`, `Show(Window)`, `ShowDialogAsync(Window)`, `Hide()`, `Close()`, `BeginDragMove()`, `BeginDragResize()`, `Minimize()`, `ToggleMaximize()`, `GetPlacement()`, `ApplyPlacement()`, `TryGetPlatformHandle()`, `StorageProvider`, `Launcher`, `Notifications`, `MenuBar`, `Host`
  - `AwAUI.MacOS.MacWindow`: `WindowHandle` (`NSWindow`), `ViewHandle` (`NSView`), `Surface`, `ClientSize`, `RenderScale`, `PreferredScrollbarStyle`, `SupportsTrackpadBounce`, `Backdrop`, `CornerPreference`, `Theme`, `TitleBarColor`, `TitleBarInsets`, `FrameClock`, `RefreshInterval`, `IsOccluded`, `PresentationMode`, `InLiveResize`, `CaptureContent()`

- **2D Self-Drawing & Native Hosting**:
  - `AwAUI.UI.DrawingSurface`: `Measure`, `Baseline`, `Draw` (`Action<DrawingSurfacePaintContext>`), `DrawTile`, `TileSize`, `PaintVersion`, `LayoutVersion`, `AlwaysRepaint`, `ClipToBounds`, `PaintOverflow`, `TextInputClient`, `OnContentBoxChanged`
  - `AwAUI.UI.DrawingSurfacePaintContext`: `DrawingContext`, `ContentBox`, `TextEngine`, `Style`, `Scale`
  - `AwAUI.Graphics.DrawingContext`: `Save/Restore`, `Translate/Transform`, `ClipRect/ClipRoundRect/ClipPath`, `FillRect/FillRoundRect/StrokeRect/StrokeRoundRect`, `DrawLine/DrawPolyline/DrawLines`, `FillPath/StrokePath`, `FillEllipse/FillCircle`, `DrawGlyphRun/DrawHorizontalGlyphRun`, `DrawImage`, `DrawGpuSurface`, `DrawBoxShadow`, `DrawBackdrop`, `PushLayer/PopLayer`, `DrawSmoothCurve/FillArea`, `FillRects/FillRoundRects/FillCircles`
  - `AwAUI.Graphics.Bitmap`: `new Bitmap(PixelSize, PixelFormat)`, `Address`, `RowBytes`, `GetRow(y)`, `FromRgbaUnpremultiplied`, `ToRgbaUnpremultiplied`, `Invalidate()`, `Dispose()`
  - `AwAUI.UI.NativeViewHost`: `Handle` (`NativeViewHandle`), `Snapshot`, `SuppressNativeView`, `OnHostChanged`, `OnOverlayOcclusionChanged`
  - `AwAUI.Platform.NativeViewLayout`: `(Bounds, ClipRect, ClipRadius, ZOrder, IsVisible, RenderScale)`

- **Platform Services**:
  - `AwAUI.Platform.StorageProvider`: `PickFilesAsync`, `PickSaveFileAsync`, `PickFolderAsync`, `OpenFilesAsync`, `OpenFileAsync`, `SaveFileAsync`, `OpenFolderAsync`
  - `AwAUI.Platform.Clipboard`: `GetTextAsync`, `SetTextAsync`, `GetHtmlAsync`, `SetHtmlAsync`, `GetImageAsync`, `SetImageAsync`, `GetFilesAsync`, `SetFilesAsync`, `ClearAsync`
  - `AwAUI.Platform.NativeMenuBar`: `IsSupported`, `Menu` (`NativeMenu`)
  - `AwAUI.Platform.IWindowDragDropEvents`: `OnDragEnter`, `OnDragOver`, `OnDragLeave`, `OnDrop`
