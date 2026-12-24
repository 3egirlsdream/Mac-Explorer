#if WINDOWS
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Preview;
using SkiaSharp;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// Direct WinRT COM vtable PDF renderer using Windows.Data.Pdf.PdfDocument without referencing
/// Microsoft.Windows.SDK.NET.dll (zero added package size, zero macOS footprint).
/// Renders pages into Avalonia Bitmaps so host theming and rounded corners work cleanly with no HWND airspace.
/// </summary>
internal static unsafe class WindowsPdfPreviewNative
{
    private static readonly Guid IID_IPdfDocumentStatics = new("433a0b5f-c007-4788-90f2-08143d922599");
    private static readonly Guid IID_IPdfDocument = new("ac7ebedd-80fa-4089-846e-81b77ff5a86c");
    private static readonly Guid IID_IPdfPage = new("9db4b0c8-5320-4cfc-ad76-493fdad0e594");
    private static readonly Guid IID_IPdfPageRenderOptions = new("3c98056f-b7cf-4c29-9a04-52d90267f425");
    private static readonly Guid IID_IRandomAccessStream = new("905a0fe1-bc53-11df-8c49-001e4fc686da");
    private static readonly Guid IID_IStream = new("0000000c-0000-0000-c000-000000000046");
    private static readonly Guid IID_IAsyncInfo = new("00000036-0000-0000-c000-000000000046");
    private static readonly Guid IID_IClosable = new("30d5a829-7fa4-4026-83bb-d75bae4ea99e");

    private const uint STGM_READ = 0x00000000;
    private const uint STGM_SHARE_DENY_WRITE = 0x00000020;
    private const int BSOS_DEFAULT = 0;
    private const int AsyncStatusStarted = 0;
    private const int AsyncStatusCompleted = 1;

    internal sealed class PdfSession : IDisposable
    {
        private static int s_activeSessions;
        private readonly object _gate = new();
        private IntPtr _pdfDocument;
        private IntPtr _randomAccessStream;
        private IntPtr _fileStream;
        private bool _disposed;

        public uint PageCount { get; }
        public bool IsLocked { get; }

        private PdfSession(IntPtr pdfDoc, IntPtr ras, IntPtr fileStream, uint pageCount, bool isLocked)
        {
            _pdfDocument = pdfDoc;
            _randomAccessStream = ras;
            _fileStream = fileStream;
            PageCount = pageCount;
            IsLocked = isLocked;
            Interlocked.Increment(ref s_activeSessions);
        }

        public static PdfSession? TryOpen(string path, CancellationToken token, out bool isPasswordProtected)
        {
            isPasswordProtected = false;
            if (!File.Exists(path)) return null;
            _ = RoInitialize(1);

            IntPtr fileStream = IntPtr.Zero;
            IntPtr ras = IntPtr.Zero;
            IntPtr statics = IntPtr.Zero;
            IntPtr asyncOp = IntPtr.Zero;
            IntPtr pdfDoc = IntPtr.Zero;

            try
            {
                if (SHCreateStreamOnFileEx(path, STGM_READ | STGM_SHARE_DENY_WRITE, 0, false, IntPtr.Zero, out fileStream) < 0 || fileStream == IntPtr.Zero)
                    return null;

                var iidRas = IID_IRandomAccessStream;
                if (CreateRandomAccessStreamOverStream(fileStream, BSOS_DEFAULT, ref iidRas, out ras) < 0 || ras == IntPtr.Zero)
                    return null;

                statics = GetActivationFactory("Windows.Data.Pdf.PdfDocument", IID_IPdfDocumentStatics);
                if (statics == IntPtr.Zero)
                    return null;

                // IPdfDocumentStatics::LoadFromStreamAsync = slot 8
                if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)VTable(statics)[8])(statics, ras, &asyncOp) < 0 || asyncOp == IntPtr.Zero)
                    return null;

                if (!WaitForAsync(asyncOp, token, TimeSpan.FromSeconds(8)))
                    return null;

                // IAsyncOperation<PdfDocument>::GetResults = slot 8
                if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)VTable(asyncOp)[8])(asyncOp, &pdfDoc) < 0 || pdfDoc == IntPtr.Zero)
                {
                    // Password-protected PDFs commonly surface HRESULT E_ACCESSDENIED / ERROR_WRONG_PASSWORD.
                    isPasswordProtected = true;
                    return null;
                }

                // IPdfDocument::get_IsPasswordProtected = slot 8
                byte locked = 0;
                if (((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)VTable(pdfDoc)[8])(pdfDoc, &locked) >= 0 && locked != 0)
                {
                    isPasswordProtected = true;
                    Release(pdfDoc);
                    pdfDoc = IntPtr.Zero;
                    return null;
                }

                // IPdfDocument::get_PageCount = slot 7
                uint count = 0;
                if (((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)VTable(pdfDoc)[7])(pdfDoc, &count) < 0 || count == 0)
                {
                    Release(pdfDoc);
                    pdfDoc = IntPtr.Zero;
                    return null;
                }

                var session = new PdfSession(pdfDoc, ras, fileStream, count, false);
                pdfDoc = ras = fileStream = IntPtr.Zero;
                return session;
            }
            catch
            {
                return null;
            }
            finally
            {
                Release(asyncOp);
                Release(statics);
                Release(pdfDoc);
                CloseAndRelease(ras);
                Release(fileStream);
            }
        }

        public byte[]? RenderPagePng(uint pageIndex, int maxEdgePx, CancellationToken token)
            => RenderPagePngInternal(pageIndex, maxEdgePx, dpi: 0, token);

        public byte[]? RenderPagePngByDpi(uint pageIndex, int dpi, CancellationToken token)
            => RenderPagePngInternal(pageIndex, maxEdgePx: 0, dpi: Math.Clamp(dpi, 72, 400), token);

        private byte[]? RenderPagePngInternal(uint pageIndex, int maxEdgePx, int dpi, CancellationToken token)
        {
            lock (_gate)
            {
                if (_disposed || _pdfDocument == IntPtr.Zero || pageIndex >= PageCount)
                    return null;

                IntPtr page = IntPtr.Zero;
                IntPtr memStream = IntPtr.Zero;
                IntPtr options = IntPtr.Zero;
                IntPtr action = IntPtr.Zero;
                IntPtr comStream = IntPtr.Zero;
                try
                {
                    // IPdfDocument::GetPage = slot 6
                    if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)VTable(_pdfDocument)[6])(_pdfDocument, pageIndex, &page) < 0 || page == IntPtr.Zero)
                        return null;

                    // IPdfPage::get_Size = slot 10 (WinRT DIPs at 96 DPI)
                    WinRtSize size = default;
                    ((delegate* unmanaged[Stdcall]<IntPtr, WinRtSize*, int>)VTable(page)[10])(page, &size);
                    var maxSide = Math.Max(size.Width, size.Height);
                    uint dstW = 0, dstH = 0;
                    if (maxSide > 0)
                    {
                        double scale;
                        if (dpi > 0)
                        {
                            scale = dpi / 96.0;
                            if (maxSide * scale > 4096) scale = 4096.0 / maxSide;
                            if (maxSide * scale < 256) scale = 256.0 / maxSide;
                        }
                        else
                        {
                            var clampEdge = Math.Clamp(maxEdgePx, 256, BoundedImageDecoder.MaxOutputEdge);
                            scale = clampEdge / maxSide;
                        }
                        dstW = (uint)Math.Max(1, Math.Round(size.Width * scale));
                        dstH = (uint)Math.Max(1, Math.Round(size.Height * scale));
                    }

                    IntPtr memStreamInspectable = IntPtr.Zero;
                    IntPtr optionsInspectable = IntPtr.Zero;
                    memStreamInspectable = ActivateInstance("Windows.Storage.Streams.InMemoryRandomAccessStream");
                    if (memStreamInspectable == IntPtr.Zero) return null;
                    memStream = QueryInterface(memStreamInspectable, IID_IRandomAccessStream);
                    Release(memStreamInspectable);
                    if (memStream == IntPtr.Zero) return null;

                    optionsInspectable = ActivateInstance("Windows.Data.Pdf.PdfPageRenderOptions");
                    if (optionsInspectable != IntPtr.Zero)
                    {
                        options = QueryInterface(optionsInspectable, IID_IPdfPageRenderOptions);
                        Release(optionsInspectable);
                        if (options != IntPtr.Zero && dstW > 0 && dstH > 0)
                        {
                            ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)VTable(options)[9])(options, dstW);
                            ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)VTable(options)[11])(options, dstH);
                        }
                    }

                    var hr = options != IntPtr.Zero
                        ? ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr*, int>)VTable(page)[7])(page, memStream, options, &action)
                        : ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)VTable(page)[6])(page, memStream, &action);
                    if (hr < 0 || action == IntPtr.Zero) return null;

                    if (!WaitForAsync(action, token, TimeSpan.FromSeconds(8)))
                        return null;

                    // Seek back to start (slot 11)
                    ((delegate* unmanaged[Stdcall]<IntPtr, ulong, int>)VTable(memStream)[11])(memStream, 0);

                    var iidStream = IID_IStream;
                    if (CreateStreamOverRandomAccessStream(memStream, ref iidStream, out comStream) < 0 || comStream == IntPtr.Zero)
                        return null;

                    return ReadStreamBounded(comStream, BoundedImageDecoder.MaxEncodedBytes);
                }
                catch
                {
                    return null;
                }
                finally
                {
                    Release(comStream);
                    Release(action);
                    Release(options);
                    CloseAndRelease(memStream);
                    Release(page);
                }
            }
        }

        public void Dispose()
        {
            bool shouldFreeUnused;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                Release(_pdfDocument); _pdfDocument = IntPtr.Zero;
                Release(_randomAccessStream); _randomAccessStream = IntPtr.Zero;
                Release(_fileStream); _fileStream = IntPtr.Zero;
                shouldFreeUnused = Interlocked.Decrement(ref s_activeSessions) == 0;
            }
            // On Windows 11 ARM64, releasing the last rendered PdfDocument without draining
            // unused COM/WinRT libraries triggers an exit-time access violation in ntdll.dll.
            if (shouldFreeUnused)
                CoFreeUnusedLibraries();
        }
    }

    internal static Task<string[]> RenderPdfToImageFilesAsync(
        string pdfPath,
        string pagesDir,
        string ext,
        int dpi,
        string pageRange,
        double quality01,
        Action<double>? onProgress,
        CancellationToken token)
    {
        return Task.Run(() =>
        {
            using var session = PdfSession.TryOpen(pdfPath, token, out var locked);
            if (locked)
                throw new InvalidOperationException(LocalizationText.Get("PDF 已加密，无法转换为图片。"));
            if (session == null)
                throw new InvalidDataException(LocalizationText.Get("无法打开 PDF 文件。"));

            var pages = ParsePdfPageRange(pageRange, (int)session.PageCount);
            if (pages.Count == 0)
                throw new ArgumentException(LocalizationText.Get("无效的页码范围。"), nameof(pageRange));

            Directory.CreateDirectory(pagesDir);
            var isJpeg = string.Equals(ext, "jpg", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, "jpeg", StringComparison.OrdinalIgnoreCase);
            var jpegQuality = Math.Clamp((int)Math.Round(quality01 * 100.0), 10, 100);
            var width = Math.Max(3, session.PageCount.ToString().Length);
            var names = new List<string>(pages.Count);

            for (var i = 0; i < pages.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var pageIndex = (uint)(pages[i] - 1);
                var pngBytes = session.RenderPagePngByDpi(pageIndex, dpi, token)
                    ?? throw new IOException(LocalizationText.Get("转换未生成有效文件。"));

                var fileName = $"page-{pages[i].ToString().PadLeft(width, '0')}.{(isJpeg ? "jpg" : "png")}";
                var outPath = Path.Combine(pagesDir, fileName);
                if (isJpeg)
                {
                    using var bitmap = SKBitmap.Decode(pngBytes)
                        ?? throw new IOException(LocalizationText.Get("转换未生成有效文件。"));
                    using var image = SKImage.FromBitmap(bitmap);
                    using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, jpegQuality)
                        ?? throw new IOException(LocalizationText.Get("转换未生成有效文件。"));
                    using var fs = File.Create(outPath);
                    encoded.SaveTo(fs);
                }
                else
                {
                    File.WriteAllBytes(outPath, pngBytes);
                }

                names.Add(fileName);
                onProgress?.Invoke((i + 1) * 100.0 / pages.Count);
            }

            return names.ToArray();
        }, token);
    }

    internal static List<int> ParsePdfPageRange(string? spec, int pageCount)
    {
        var result = new List<int>();
        if (pageCount <= 0) return result;
        if (string.IsNullOrWhiteSpace(spec) || string.Equals(spec.Trim(), "all", StringComparison.OrdinalIgnoreCase))
        {
            for (var p = 1; p <= pageCount; p++) result.Add(p);
            return result;
        }

        var seen = new HashSet<int>();
        foreach (var raw in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = raw.IndexOf('-');
            if (dash >= 0)
            {
                if (!int.TryParse(raw[..dash].Trim(), out var start) || !int.TryParse(raw[(dash + 1)..].Trim(), out var end))
                    continue;
                if (start > end) (start, end) = (end, start);
                for (var p = Math.Max(1, start); p <= Math.Min(pageCount, end); p++)
                    if (seen.Add(p)) result.Add(p);
            }
            else if (int.TryParse(raw, out var single) && single >= 1 && single <= pageCount && seen.Add(single))
            {
                result.Add(single);
            }
        }
        return result;
    }

    internal sealed class WindowsPdfPreviewView : UserControl, INativeEmbeddedPreviewView
    {
        private readonly PdfSession _session;
        private readonly Image _image = new() { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _pageLabel = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly AppButton _prevBtn = new() { Content = "‹", Classes = { "ghost", "compact", "icon-action" } };
        private readonly AppButton _nextBtn = new() { Content = "›", Classes = { "ghost", "compact", "icon-action" } };
        private readonly Dictionary<int, Bitmap> _pageCache = new();
        private readonly LinkedList<int> _lru = new();
        private CancellationTokenSource? _renderCts;
        private int _currentPage;
        private int _maxEdge;
        private bool _disposed;

        public Control View => this;
        public bool IsReady => !_disposed;
        public bool RequiresBottomToolbarInset => false;
        public event Action<Key>? KeyForwarded { add { } remove { } }
        public event Action<PreviewOutcome>? StateChanged;

        public WindowsPdfPreviewView(PdfSession session, int maxEdgePx)
        {
            _session = session;
            _maxEdge = Math.Clamp(maxEdgePx, 640, BoundedImageDecoder.MaxOutputEdge);

            var pager = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { _prevBtn, _pageLabel, _nextBtn }
            };
            _prevBtn.Click += (_, _) => ShowPage(_currentPage - 1);
            _nextBtn.Click += (_, _) => ShowPage(_currentPage + 1);

            var root = new Grid { RowDefinitions = RowDefinitions.Parse("*,Auto"), RowSpacing = 6 };
            root.Children.Add(new Border
            {
                Child = _image,
                ClipToBounds = true
            });
            var footer = new Border { Child = pager, Margin = new Thickness(0, 0, 0, 4), IsVisible = session.PageCount > 1 };
            Grid.SetRow(footer, 1);
            root.Children.Add(footer);
            Content = root;

            ShowPage(0);
            StateChanged?.Invoke(PreviewOutcome.Ready);
        }

        private void ShowPage(int index)
        {
            if (_disposed || _session.PageCount == 0) return;
            index = Math.Clamp(index, 0, (int)_session.PageCount - 1);
            _currentPage = index;
            _pageLabel.Text = $"{index + 1} / {_session.PageCount}";
            _prevBtn.IsEnabled = index > 0;
            _nextBtn.IsEnabled = index + 1 < _session.PageCount;

            if (_pageCache.TryGetValue(index, out var cached))
            {
                TouchLru(index);
                _image.Source = cached;
                return;
            }

            _renderCts?.Cancel();
            _renderCts?.Dispose();
            var cts = _renderCts = new CancellationTokenSource();
            var token = cts.Token;
            var edge = _maxEdge;
            _ = Task.Run(() =>
            {
                var bytes = _session.RenderPagePng((uint)index, edge, token);
                if (bytes == null || token.IsCancellationRequested) return;
                var bmp = BoundedImageDecoder.Decode(bytes, edge, token);
                if (bmp == null || token.IsCancellationRequested) { bmp?.Dispose(); return; }
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || token.IsCancellationRequested) { bmp.Dispose(); return; }
                    CachePage(index, bmp);
                    if (_currentPage == index) _image.Source = bmp;
                });
            }, token);
        }

        private void CachePage(int index, Bitmap bmp)
        {
            if (_pageCache.TryGetValue(index, out var old))
            {
                old.Dispose();
                _lru.Remove(index);
            }
            _pageCache[index] = bmp;
            _lru.AddFirst(index);
            while (_lru.Count > 4)
            {
                var oldest = _lru.Last!.Value;
                _lru.RemoveLast();
                if (_pageCache.Remove(oldest, out var evicted))
                    evicted.Dispose();
            }
        }

        private void TouchLru(int index)
        {
            _lru.Remove(index);
            _lru.AddFirst(index);
        }

        public void SetOccluded(bool occluded) { }

        public void UpdateAppearance(bool isDark, double cornerRadius, PreviewScrollBarPalette? scrollbars = null)
        {
            // Host brushes update automatically via DynamicResource; never re-render PDF pages on theme switch.
        }

        public void UpdateViewport(double widthDip, double heightDip, double renderScaling)
        {
            var next = Math.Clamp((int)Math.Ceiling(Math.Max(widthDip, heightDip) * renderScaling), 640, BoundedImageDecoder.MaxOutputEdge);
            if (Math.Abs(next - _maxEdge) >= 256)
                _maxEdge = next;
        }

        public void RestoreHostFocus(TopLevel? topLevel) { }

        public void NavigateTo(int page, string? query)
            => ShowPage(Math.Max(0, page - 1));

        public void Play() { }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _renderCts?.Cancel();
            _renderCts?.Dispose();
            _renderCts = null;
            _image.Source = null;
            foreach (var bmp in _pageCache.Values) bmp.Dispose();
            _pageCache.Clear();
            _lru.Clear();
            _session.Dispose();
        }
    }

    private static byte[]? ReadStreamBounded(IntPtr comStream, int maxBytes)
    {
        using var ms = new MemoryStream();
        var buf = new byte[65536];
        fixed (byte* pBuf = buf)
        {
            while (true)
            {
                uint read = 0;
                var hr = ((delegate* unmanaged[Stdcall]<IntPtr, byte*, uint, uint*, int>)VTable(comStream)[3])(comStream, pBuf, (uint)buf.Length, &read);
                if (hr < 0 || read == 0) break;
                if (ms.Length + read > maxBytes) return null;
                ms.Write(buf, 0, (int)read);
            }
        }
        return ms.Length > 0 ? ms.ToArray() : null;
    }

    private static bool WaitForAsync(IntPtr asyncObj, CancellationToken token, TimeSpan timeout)
    {
        var info = QueryInterface(asyncObj, IID_IAsyncInfo);
        if (info == IntPtr.Zero) return false;
        try
        {
            var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
            while (true)
            {
                if (token.IsCancellationRequested || Environment.TickCount64 > deadline)
                {
                    ((delegate* unmanaged[Stdcall]<IntPtr, int>)VTable(info)[9])(info);
                    return false;
                }
                int status = 0;
                if (((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)VTable(info)[7])(info, &status) < 0)
                    return false;
                if (status == AsyncStatusCompleted) return true;
                if (status != AsyncStatusStarted) return false;
                Thread.Sleep(5);
            }
        }
        finally { Release(info); }
    }

    private static IntPtr GetActivationFactory(string className, Guid iid)
    {
        if (WindowsCreateString(className, (uint)className.Length, out var hClass) < 0) return IntPtr.Zero;
        try { return RoGetActivationFactory(hClass, ref iid, out var factory) >= 0 ? factory : IntPtr.Zero; }
        finally { WindowsDeleteString(hClass); }
    }

    private static IntPtr ActivateInstance(string className)
    {
        if (WindowsCreateString(className, (uint)className.Length, out var hClass) < 0) return IntPtr.Zero;
        try { return RoActivateInstance(hClass, out var instance) >= 0 ? instance : IntPtr.Zero; }
        finally { WindowsDeleteString(hClass); }
    }

    private static IntPtr* VTable(IntPtr obj) => *(IntPtr**)obj;
    private static IntPtr QueryInterface(IntPtr obj, Guid iid)
    {
        if (obj == IntPtr.Zero) return IntPtr.Zero;
        IntPtr ppv = IntPtr.Zero;
        return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)VTable(obj)[0])(obj, &iid, &ppv) >= 0 ? ppv : IntPtr.Zero;
    }
    private static void Release(IntPtr obj)
    {
        if (obj != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)VTable(obj)[2])(obj);
    }
    private static void CloseAndRelease(IntPtr obj)
    {
        if (obj == IntPtr.Zero) return;
        var closable = QueryInterface(obj, IID_IClosable);
        if (closable != IntPtr.Zero)
        {
            try { ((delegate* unmanaged[Stdcall]<IntPtr, int>)VTable(closable)[6])(closable); }
            finally { Release(closable); }
        }
        Release(obj);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRtSize { public float Width, Height; }

    [DllImport("combase.dll")] private static extern int RoInitialize(int initType);
    [DllImport("combase.dll")] private static extern int RoActivateInstance(IntPtr activatableClassId, out IntPtr instance);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr hstring);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern int SHCreateStreamOnFileEx(string pszFile, uint grfMode, uint dwAttributes, [MarshalAs(UnmanagedType.Bool)] bool fCreate, IntPtr pstmTemplate, out IntPtr ppstm);
    [DllImport("shcore.dll")] private static extern int CreateRandomAccessStreamOverStream(IntPtr stream, int options, ref Guid riid, out IntPtr ppv);
    [DllImport("shcore.dll")] private static extern int CreateStreamOverRandomAccessStream(IntPtr randomAccessStream, ref Guid riid, out IntPtr ppv);
    [DllImport("ole32.dll")] private static extern void CoFreeUnusedLibraries();
}
#endif
