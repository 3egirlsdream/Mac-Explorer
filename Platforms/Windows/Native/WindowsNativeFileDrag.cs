using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using MacExplorer.Platforms.Windows.Windowing;
using MacExplorer.Views;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// NativeAOT-safe Win32 OLE file drag source with a hardware-composited layered preview window
/// and smooth pickup, live-tracking, drop-absorb, and cancel snap-back animations.
/// Works identically for single-file and multi-file (batch) drags, both inside MExplorer
/// and when dragging out to Windows Explorer, Desktop, or external applications.
/// </summary>
internal static unsafe class WindowsNativeFileDrag
{
    private const uint CF_HDROP = 15;
    private const uint DVASPECT_CONTENT = 1;
    private const uint TYMED_HGLOBAL = 1;
    private const uint DATADIR_GET = 1;

    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint GMEM_ZEROINIT = 0x0040;
    private const uint GHND = GMEM_MOVEABLE | GMEM_ZEROINIT;

    private const uint DROPEFFECT_NONE = 0;
    private const uint DROPEFFECT_COPY = 1;
    private const uint DROPEFFECT_MOVE = 2;
    private const uint DROPEFFECT_LINK = 4;

    private const uint MK_LBUTTON = 0x0001;
    private const uint MK_RBUTTON = 0x0002;
    private const uint MK_MBUTTON = 0x0010;

    private const int S_OK = 0;
    private const int S_FALSE = 1;
    private const int DRAGDROP_S_DROP = 0x00040100;
    private const int DRAGDROP_S_CANCEL = 0x00040101;
    private const int DRAGDROP_S_USEDEFAULTCURSORS = 0x00040102;
    private const int DATA_S_SAMEFORMATETC = 0x00040130;

    private const int E_NOINTERFACE = unchecked((int)0x80004002);
    private const int E_POINTER = unchecked((int)0x80004003);
    private const int E_NOTIMPL = unchecked((int)0x80004001);
    private const int E_OUTOFMEMORY = unchecked((int)0x8007000E);
    private const int E_INVALIDARG = unchecked((int)0x80070057);
    private const int DV_E_FORMATETC = unchecked((int)0x80040064);
    private const int DV_E_TYMED = unchecked((int)0x80040069);
    private const int OLE_E_ADVISENOTSUPPORTED = unchecked((int)0x80040003);
    private const int STG_E_MEDIUMFULL = unchecked((int)0x80030070);

    private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IID_IDataObject = new("0000010E-0000-0000-C000-000000000046");
    private static readonly Guid IID_IDropSource = new("00000121-0000-0000-C000-000000000046");

    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;

    private const int SW_SHOWNOACTIVATE = 4;
    private const uint ULW_ALPHA = 0x00000002;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;

    private const uint WM_NCHITTEST = 0x0084;
    private const uint WM_MOUSEACTIVATE = 0x0021;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_NCDESTROY = 0x0082;
    private const int HTTRANSPARENT = -1;
    private const int MA_NOACTIVATE = 3;
    private const int GWLP_USERDATA = -21;
    private static readonly IntPtr IDC_ARROW = new(32512);
    private static readonly IntPtr AnimationTimerId = new(1);
    private static readonly uint CurrentProcessId = (uint)Environment.ProcessId;

    private const string OverlayWindowClassName = "MExplorer_DragPreviewOverlay";

    private static bool _isDragging;
    private static bool _overlayClassRegistered;
    private static DragPreviewOverlay? _activeEndingOverlay;

    private static readonly void** DataObjectVTable = CreateDataObjectVTable();
    private static readonly void** DropSourceVTable = CreateDropSourceVTable();

    internal static bool TryBeginFileDrag(
        TopLevel topLevel,
        IReadOnlyList<string> paths,
        Bitmap preview,
        DragDropEffects allowedEffects,
        Action<FileDragSessionEvent>? callback = null)
    {
        if (!OperatingSystem.IsWindows() || _isDragging || paths.Count == 0)
            return false;

        var ownerHwnd = topLevel.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (ownerHwnd == IntPtr.Zero || !IsWindow(ownerHwnd))
            return false;

        var normalizedPaths = NormalizeWindowsPaths(paths);
        if (normalizedPaths.Length == 0)
            return false;

        if (!GetCursorPos(out var startCursor))
            return false;

        var oleInitHr = OleInitialize(IntPtr.Zero);
        var shouldUninitOle = oleInitHr >= 0;

        byte[]? bgraPixels = null;
        int pixelWidth;
        int pixelHeight;
        try
        {
            (bgraPixels, pixelWidth, pixelHeight) = ExtractPremultipliedBgraPixels(preview);
        }
        catch (Exception ex)
        {
            if (shouldUninitOle) OleUninitialize();
            Trace.TraceWarning($"Windows drag preview extraction failed: {ex.Message}");
            return false;
        }

        if (bgraPixels == null || pixelWidth <= 0 || pixelHeight <= 0)
        {
            if (shouldUninitOle) OleUninitialize();
            return false;
        }

        _activeEndingOverlay?.DestroyImmediately();
        _activeEndingOverlay = null;

        var scale = topLevel.RenderScaling > 0 ? topLevel.RenderScaling : 1.0;
        var overlay = new DragPreviewOverlay(bgraPixels, pixelWidth, pixelHeight, startCursor.X, startCursor.Y, WindowsWindowChrome.PrefersReducedMotion);
        var overlayShown = overlay.TryShow();

        var dataObjectState = new ManagedDataObject(normalizedPaths);
        var dropSourceState = new ManagedDropSource(overlay, callback, scale, startCursor);

        var pDataObject = CreateComObject(DataObjectVTable, dataObjectState);
        var pDropSource = CreateComObject(DropSourceVTable, dropSourceState);

        _isDragging = true;
        var finalEffect = DragDropEffects.None;
        var dropped = false;
        try
        {
            callback?.Invoke(new(FileDragPhase.Started, new Point(startCursor.X / scale, startCursor.Y / scale), DragDropEffects.None));

            var hr = DoDragDrop((IntPtr)pDataObject, (IntPtr)pDropSource, ToOleDropEffects(allowedEffects), out var dwEffect);
            dropped = hr == DRAGDROP_S_DROP && dwEffect != DROPEFFECT_NONE;
            finalEffect = FromOleDropEffects(dwEffect);
            return true;
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Windows native file drag failed: {ex}");
            return false;
        }
        finally
        {
            _isDragging = false;
            ReleaseComObject(pDropSource);
            ReleaseComObject(pDataObject);

            if (overlayShown)
            {
                _activeEndingOverlay = overlay;
                overlay.BeginEndAnimation(dropped, () =>
                {
                    if (ReferenceEquals(_activeEndingOverlay, overlay))
                        _activeEndingOverlay = null;
                });
            }
            else
            {
                overlay.DestroyImmediately();
            }

            GetCursorPos(out var endCursor);
            callback?.Invoke(new(FileDragPhase.Ended, new Point(endCursor.X / scale, endCursor.Y / scale), finalEffect));

            if (shouldUninitOle)
                OleUninitialize();
        }
    }

    internal static string[] NormalizeWindowsPaths(IEnumerable<string> paths)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            var normalized = Path.TrimEndingDirectorySeparator(raw.Trim());
            if (normalized.Length == 0)
                continue;
            if (seen.Add(normalized))
                result.Add(normalized);
        }
        return result.ToArray();
    }

    private static (byte[] Pixels, int Width, int Height) ExtractPremultipliedBgraPixels(Bitmap preview)
    {
        var size = preview.PixelSize;
        if (size.Width <= 0 || size.Height <= 0)
            return ([], 0, 0);

        using var wb = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var fb = wb.Lock();
        preview.CopyPixels(fb);

        var rowBytes = size.Width * 4;
        var data = new byte[rowBytes * size.Height];
        for (var y = 0; y < size.Height; y++)
            Marshal.Copy(fb.Address + y * fb.RowBytes, data, y * rowBytes, rowBytes);

        return (data, size.Width, size.Height);
    }

    private static uint ToOleDropEffects(DragDropEffects effects)
    {
        uint result = DROPEFFECT_NONE;
        if (effects.HasFlag(DragDropEffects.Copy)) result |= DROPEFFECT_COPY;
        if (effects.HasFlag(DragDropEffects.Move)) result |= DROPEFFECT_MOVE;
        if (effects.HasFlag(DragDropEffects.Link)) result |= DROPEFFECT_LINK;
        return result;
    }

    private static DragDropEffects FromOleDropEffects(uint effects)
    {
        var result = DragDropEffects.None;
        if ((effects & DROPEFFECT_COPY) != 0) result |= DragDropEffects.Copy;
        if ((effects & DROPEFFECT_MOVE) != 0) result |= DragDropEffects.Move;
        if ((effects & DROPEFFECT_LINK) != 0) result |= DragDropEffects.Link;
        return result;
    }

    private static IntPtr BuildDropFilesHGlobal(string[] paths)
    {
        var sb = new StringBuilder();
        foreach (var p in paths)
        {
            sb.Append(p);
            sb.Append('\0');
        }
        sb.Append('\0');

        var textBytes = Encoding.Unicode.GetBytes(sb.ToString());
        var headerSize = Marshal.SizeOf<DROPFILES>();
        var totalSize = headerSize + textBytes.Length;

        var hGlobal = GlobalAlloc(GHND, (UIntPtr)totalSize);
        if (hGlobal == IntPtr.Zero)
            return IntPtr.Zero;

        var ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(hGlobal);
            return IntPtr.Zero;
        }

        try
        {
            var header = new DROPFILES
            {
                pFiles = (uint)headerSize,
                ptX = 0,
                ptY = 0,
                fNC = 0,
                fWide = 1
            };
            Marshal.StructureToPtr(header, ptr, false);
            Marshal.Copy(textBytes, 0, ptr + headerSize, textBytes.Length);
            return hGlobal;
        }
        catch
        {
            GlobalUnlock(hGlobal);
            GlobalFree(hGlobal);
            return IntPtr.Zero;
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
    }

    private static IntPtr CloneBytesToHGlobal(byte[] bytes)
    {
        var hGlobal = GlobalAlloc(GHND, (UIntPtr)Math.Max(1, bytes.Length));
        if (hGlobal == IntPtr.Zero)
            return IntPtr.Zero;

        var ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(hGlobal);
            return IntPtr.Zero;
        }

        try
        {
            if (bytes.Length > 0)
                Marshal.Copy(bytes, 0, ptr, bytes.Length);
            return hGlobal;
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
    }

    private static byte[]? ReadBytesFromHGlobal(IntPtr hGlobal)
    {
        if (hGlobal == IntPtr.Zero)
            return null;
        var size = (int)GlobalSize(hGlobal);
        if (size <= 0)
            return [];
        var ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
            return null;
        try
        {
            var bytes = new byte[size];
            Marshal.Copy(ptr, bytes, 0, size);
            return bytes;
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
    }

    // ── NativeAOT-safe Manual COM Object Infrastructure ──

    [StructLayout(LayoutKind.Sequential)]
    private struct ComObjectHeader
    {
        public void** VTable;
        public int RefCount;
        public IntPtr TargetHandle;
    }

    private static ComObjectHeader* CreateComObject(void** vtable, object target)
    {
        var mem = (ComObjectHeader*)NativeMemory.AllocZeroed((nuint)sizeof(ComObjectHeader));
        mem->VTable = vtable;
        mem->RefCount = 1;
        mem->TargetHandle = GCHandle.ToIntPtr(GCHandle.Alloc(target));
        return mem;
    }

    private static uint AddRefComObject(ComObjectHeader* obj)
        => (uint)System.Threading.Interlocked.Increment(ref obj->RefCount);

    private static uint ReleaseComObject(ComObjectHeader* obj)
    {
        var count = System.Threading.Interlocked.Decrement(ref obj->RefCount);
        if (count == 0)
        {
            if (obj->TargetHandle != IntPtr.Zero)
            {
                var handle = GCHandle.FromIntPtr(obj->TargetHandle);
                obj->TargetHandle = IntPtr.Zero;
                if (handle.IsAllocated)
                    handle.Free();
            }
            NativeMemory.Free(obj);
        }
        return (uint)Math.Max(0, count);
    }

    private static T? GetTarget<T>(ComObjectHeader* obj) where T : class
    {
        if (obj == null || obj->TargetHandle == IntPtr.Zero)
            return null;
        return GCHandle.FromIntPtr(obj->TargetHandle).Target as T;
    }

    // ── Managed IDataObject State + VTable ──

    private sealed class ManagedDataObject(string[] paths)
    {
        public readonly string[] Paths = paths;
        public readonly Dictionary<(ushort Format, uint Aspect, int Lindex), byte[]> ExtraFormats = [];
    }

    private static void** CreateDataObjectVTable()
    {
        var vtable = (void**)NativeMemory.AllocZeroed(12, (nuint)sizeof(void*));
        vtable[0] = (delegate* unmanaged[Stdcall]<ComObjectHeader*, Guid*, void**, int>)&DataObject_QueryInterface;
        vtable[1] = (delegate* unmanaged[Stdcall]<ComObjectHeader*, uint>)&Com_AddRef;
        vtable[2] = (delegate* unmanaged[Stdcall]<ComObjectHeader*, uint>)&Com_Release;
        vtable[3] = (delegate* unmanaged[Stdcall]<ComObjectHeader*, FORMATETC*, STGMEDIUM*, int>)&DataObject_GetData;
        vtable[4] = (delegate* unmanaged[Stdcall]<ComObjectHeader*, FORMATETC*, STGMEDIUM*, int>)&DataObject_GetDataHere;
        vtable[5] = (delegate* unmanaged[Stdcall]<ComObjectHeader*, FORMATETC*, int>)&DataObject_QueryGetData;
        vtable[6] = (delegate* unmanaged[Stdcall]<ComObjectHeader*, FORMATETC*, FORMATETC*, int>)&DataObject_GetCanonicalFormatEtc;
        vtable[7] = (delegate* unmanaged[Stdcall]<ComObjectHeader*, FORMATETC*, STGMEDIUM*, int, int>)&DataObject_SetData;
        vtable[8] = (delegate* unmanaged[Stdcall]<ComObjectHeader*, uint, void**, int>)&DataObject_EnumFormatEtc;
        vtable[9] = (delegate* unmanaged[Stdcall]<ComObjectHeader*, FORMATETC*, uint, void*, uint*, int>)&DataObject_DAdvise;
        vtable[10] = (delegate* unmanaged[Stdcall]<ComObjectHeader*, uint, int>)&DataObject_DUnadvise;
        vtable[11] = (delegate* unmanaged[Stdcall]<ComObjectHeader*, void**, int>)&DataObject_EnumDAdvise;
        return vtable;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObject_QueryInterface(ComObjectHeader* thisPtr, Guid* riid, void** ppvObject)
    {
        if (ppvObject == null || riid == null)
            return E_POINTER;
        *ppvObject = null;
        if (*riid == IID_IUnknown || *riid == IID_IDataObject)
        {
            *ppvObject = thisPtr;
            AddRefComObject(thisPtr);
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Com_AddRef(ComObjectHeader* thisPtr) => AddRefComObject(thisPtr);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Com_Release(ComObjectHeader* thisPtr) => ReleaseComObject(thisPtr);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObject_QueryGetData(ComObjectHeader* thisPtr, FORMATETC* pFormatEtc)
    {
        if (pFormatEtc == null)
            return E_INVALIDARG;
        if ((pFormatEtc->tymed & TYMED_HGLOBAL) == 0)
            return DV_E_TYMED;
        if (pFormatEtc->dwAspect != DVASPECT_CONTENT)
            return DV_E_FORMATETC;

        if (pFormatEtc->cfFormat == CF_HDROP && (pFormatEtc->lindex == -1 || pFormatEtc->lindex == 0))
            return S_OK;

        var target = GetTarget<ManagedDataObject>(thisPtr);
        if (target != null && target.ExtraFormats.ContainsKey((pFormatEtc->cfFormat, pFormatEtc->dwAspect, pFormatEtc->lindex)))
            return S_OK;

        return DV_E_FORMATETC;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObject_GetData(ComObjectHeader* thisPtr, FORMATETC* pFormatEtc, STGMEDIUM* pMedium)
        => DataObject_GetDataCore(thisPtr, pFormatEtc, pMedium);

    private static int DataObject_GetDataCore(ComObjectHeader* thisPtr, FORMATETC* pFormatEtc, STGMEDIUM* pMedium)
    {
        if (pFormatEtc == null || pMedium == null)
            return E_INVALIDARG;

        *pMedium = default;
        if ((pFormatEtc->tymed & TYMED_HGLOBAL) == 0)
            return DV_E_TYMED;
        if (pFormatEtc->dwAspect != DVASPECT_CONTENT)
            return DV_E_FORMATETC;

        var target = GetTarget<ManagedDataObject>(thisPtr);
        if (target == null)
            return DV_E_FORMATETC;

        if (pFormatEtc->cfFormat == CF_HDROP && (pFormatEtc->lindex == -1 || pFormatEtc->lindex == 0))
        {
            var hGlobal = BuildDropFilesHGlobal(target.Paths);
            if (hGlobal == IntPtr.Zero)
                return E_OUTOFMEMORY;
            pMedium->tymed = TYMED_HGLOBAL;
            pMedium->unionmember = hGlobal;
            pMedium->pUnkForRelease = IntPtr.Zero;
            return S_OK;
        }

        if (target.ExtraFormats.TryGetValue((pFormatEtc->cfFormat, pFormatEtc->dwAspect, pFormatEtc->lindex), out var extra))
        {
            var hGlobal = CloneBytesToHGlobal(extra);
            if (hGlobal == IntPtr.Zero)
                return E_OUTOFMEMORY;
            pMedium->tymed = TYMED_HGLOBAL;
            pMedium->unionmember = hGlobal;
            pMedium->pUnkForRelease = IntPtr.Zero;
            return S_OK;
        }

        return DV_E_FORMATETC;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObject_GetDataHere(ComObjectHeader* thisPtr, FORMATETC* pFormatEtc, STGMEDIUM* pMedium)
    {
        if (pFormatEtc == null || pMedium == null)
            return E_INVALIDARG;
        if (pMedium->tymed != TYMED_HGLOBAL || pMedium->unionmember == IntPtr.Zero)
            return DV_E_TYMED;

        STGMEDIUM temp;
        var hr = DataObject_GetDataCore(thisPtr, pFormatEtc, &temp);
        if (hr != S_OK)
            return hr;

        try
        {
            var srcSize = (long)GlobalSize(temp.unionmember);
            var dstSize = (long)GlobalSize(pMedium->unionmember);
            if (srcSize > dstSize)
                return STG_E_MEDIUMFULL;

            var srcPtr = GlobalLock(temp.unionmember);
            var dstPtr = GlobalLock(pMedium->unionmember);
            if (srcPtr == IntPtr.Zero || dstPtr == IntPtr.Zero)
            {
                if (srcPtr != IntPtr.Zero) GlobalUnlock(temp.unionmember);
                if (dstPtr != IntPtr.Zero) GlobalUnlock(pMedium->unionmember);
                return E_OUTOFMEMORY;
            }
            try
            {
                Buffer.MemoryCopy((void*)srcPtr, (void*)dstPtr, dstSize, srcSize);
                return S_OK;
            }
            finally
            {
                GlobalUnlock(pMedium->unionmember);
                GlobalUnlock(temp.unionmember);
            }
        }
        finally
        {
            ReleaseStgMedium(ref temp);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObject_GetCanonicalFormatEtc(ComObjectHeader* thisPtr, FORMATETC* pFormatEtcIn, FORMATETC* pFormatEtcOut)
    {
        if (pFormatEtcOut == null)
            return E_INVALIDARG;
        *pFormatEtcOut = default;
        if (pFormatEtcIn != null)
        {
            *pFormatEtcOut = *pFormatEtcIn;
            pFormatEtcOut->ptd = IntPtr.Zero;
        }
        return DATA_S_SAMEFORMATETC;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObject_SetData(ComObjectHeader* thisPtr, FORMATETC* pFormatEtc, STGMEDIUM* pMedium, int fRelease)
    {
        if (pFormatEtc == null || pMedium == null)
            return E_INVALIDARG;

        var target = GetTarget<ManagedDataObject>(thisPtr);
        if (target == null)
            return E_INVALIDARG;

        if (pMedium->tymed != TYMED_HGLOBAL)
            return DV_E_TYMED;

        var bytes = ReadBytesFromHGlobal(pMedium->unionmember);
        if (bytes == null)
            return E_OUTOFMEMORY;

        target.ExtraFormats[(pFormatEtc->cfFormat, pFormatEtc->dwAspect, pFormatEtc->lindex)] = bytes;
        if (fRelease != 0)
            ReleaseStgMedium(ref *pMedium);
        return S_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObject_EnumFormatEtc(ComObjectHeader* thisPtr, uint dwDirection, void** ppEnumFormatEtc)
    {
        if (ppEnumFormatEtc == null)
            return E_POINTER;
        *ppEnumFormatEtc = null;
        if (dwDirection != DATADIR_GET)
            return E_NOTIMPL;

        var target = GetTarget<ManagedDataObject>(thisPtr);
        var count = 1 + (target?.ExtraFormats.Count ?? 0);
        var formats = new FORMATETC[count];
        formats[0] = new FORMATETC
        {
            cfFormat = (ushort)CF_HDROP,
            ptd = IntPtr.Zero,
            dwAspect = DVASPECT_CONTENT,
            lindex = -1,
            tymed = TYMED_HGLOBAL
        };
        if (target != null)
        {
            var idx = 1;
            foreach (var key in target.ExtraFormats.Keys)
            {
                formats[idx++] = new FORMATETC
                {
                    cfFormat = key.Format,
                    ptd = IntPtr.Zero,
                    dwAspect = key.Aspect,
                    lindex = key.Lindex,
                    tymed = TYMED_HGLOBAL
                };
            }
        }

        fixed (FORMATETC* pFormats = formats)
            return SHCreateStdEnumFmtEtc((uint)formats.Length, pFormats, ppEnumFormatEtc);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObject_DAdvise(ComObjectHeader* thisPtr, FORMATETC* pFormatEtc, uint advf, void* pAdvSink, uint* pdwConnection)
        => OLE_E_ADVISENOTSUPPORTED;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObject_DUnadvise(ComObjectHeader* thisPtr, uint dwConnection)
        => OLE_E_ADVISENOTSUPPORTED;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DataObject_EnumDAdvise(ComObjectHeader* thisPtr, void** ppEnumAdvise)
    {
        if (ppEnumAdvise != null) *ppEnumAdvise = null;
        return OLE_E_ADVISENOTSUPPORTED;
    }

    // ── Managed IDropSource State + VTable ──

    private sealed class ManagedDropSource(
        DragPreviewOverlay overlay,
        Action<FileDragSessionEvent>? callback,
        double scale,
        POINT startCursor)
    {
        private readonly DragPreviewOverlay _overlay = overlay;
        private readonly Action<FileDragSessionEvent>? _callback = callback;
        private readonly double _scale = scale;
        private POINT _lastReportedCursor = startCursor;
        private DragDropEffects _lastEffect = DragDropEffects.None;

        public void UpdateCursor(DragDropEffects? effectUpdate)
        {
            if (effectUpdate.HasValue)
                _lastEffect = effectUpdate.Value;

            if (!GetCursorPos(out var pt))
                return;

            _overlay.UpdatePositionAndEffect(pt.X, pt.Y, _lastEffect);

            if (pt.X != _lastReportedCursor.X || pt.Y != _lastReportedCursor.Y)
            {
                _lastReportedCursor = pt;
                _callback?.Invoke(new(FileDragPhase.Moved, new Point(pt.X / _scale, pt.Y / _scale), _lastEffect));
            }
        }
    }

    private static void** CreateDropSourceVTable()
    {
        var vtable = (void**)NativeMemory.AllocZeroed(5, (nuint)sizeof(void*));
        vtable[0] = (delegate* unmanaged[Stdcall]<ComObjectHeader*, Guid*, void**, int>)&DropSource_QueryInterface;
        vtable[1] = (delegate* unmanaged[Stdcall]<ComObjectHeader*, uint>)&Com_AddRef;
        vtable[2] = (delegate* unmanaged[Stdcall]<ComObjectHeader*, uint>)&Com_Release;
        vtable[3] = (delegate* unmanaged[Stdcall]<ComObjectHeader*, int, uint, int>)&DropSource_QueryContinueDrag;
        vtable[4] = (delegate* unmanaged[Stdcall]<ComObjectHeader*, uint, int>)&DropSource_GiveFeedback;
        return vtable;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DropSource_QueryInterface(ComObjectHeader* thisPtr, Guid* riid, void** ppvObject)
    {
        if (ppvObject == null || riid == null)
            return E_POINTER;
        *ppvObject = null;
        if (*riid == IID_IUnknown || *riid == IID_IDropSource)
        {
            *ppvObject = thisPtr;
            AddRefComObject(thisPtr);
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DropSource_QueryContinueDrag(ComObjectHeader* thisPtr, int fEscapePressed, uint grfKeyState)
    {
        if (fEscapePressed != 0)
            return DRAGDROP_S_CANCEL;

        if ((grfKeyState & (MK_RBUTTON | MK_MBUTTON)) != 0)
            return DRAGDROP_S_CANCEL;

        if ((grfKeyState & MK_LBUTTON) == 0)
            return DRAGDROP_S_DROP;

        try
        {
            GetTarget<ManagedDropSource>(thisPtr)?.UpdateCursor(null);
        }
        catch { }

        return S_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DropSource_GiveFeedback(ComObjectHeader* thisPtr, uint dwEffect)
    {
        try
        {
            GetTarget<ManagedDropSource>(thisPtr)?.UpdateCursor(FromOleDropEffects(dwEffect));
        }
        catch { }

        if (dwEffect == DROPEFFECT_NONE && IsCursorOverOwnProcessWindow())
        {
            var arrow = LoadCursorW(IntPtr.Zero, IDC_ARROW);
            if (arrow != IntPtr.Zero)
            {
                SetCursor(arrow);
                return S_OK;
            }
        }

        return DRAGDROP_S_USEDEFAULTCURSORS;
    }

    private static bool IsCursorOverOwnProcessWindow()
    {
        if (!GetCursorPos(out var pt))
            return false;
        var hwnd = WindowFromPoint(pt);
        if (hwnd == IntPtr.Zero)
            return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid == CurrentProcessId;
    }

    // ── Layered Floating Drag Preview Overlay + Animations ──

    private enum OverlayAnimMode { None, Pickup, SnapBack, DropAbsorb }

    private sealed class DragPreviewOverlay
    {
        private const double PickupDurationMs = 120.0;
        private const double SnapBackDurationMs = 180.0;
        private const double DropAbsorbDurationMs = 110.0;
        private const byte AlphaActive = 242;   // ~95% opacity over valid drop targets
        private const byte AlphaInactive = 196; // ~77% opacity over non-droppable areas

        private readonly byte[] _sourcePixels;
        private readonly int _width;
        private readonly int _height;
        private readonly int _originX;
        private readonly int _originY;
        private readonly bool _reducedMotion;

        private IntPtr _hwnd;
        private IntPtr _memDc;
        private IntPtr _dibBitmap;
        private IntPtr _oldBitmap;
        private IntPtr _dibBits;
        private GCHandle _selfHandle;

        private int _currentX;
        private int _currentY;
        private byte _targetAlpha = AlphaActive;
        private byte _lastPresentedAlpha;
        private double _currentScale = 1.0;

        private OverlayAnimMode _animMode;
        private long _animStartTimestamp;
        private double _animDurationMs;
        private double _endStartX;
        private double _endStartY;
        private double _endTargetX;
        private double _endTargetY;
        private byte _endStartAlpha;
        private Action? _onDestroyed;
        private bool _destroyed;

        public DragPreviewOverlay(byte[] bgraPixels, int width, int height, int originX, int originY, bool reducedMotion)
        {
            _sourcePixels = bgraPixels;
            _width = width;
            _height = height;
            _originX = originX;
            _originY = originY;
            _currentX = originX;
            _currentY = originY;
            _reducedMotion = reducedMotion;
        }

        public bool TryShow()
        {
            if (!EnsureOverlayClassRegistered())
                return false;

            if (!CreateBackingSurface())
                return false;

            var hInstance = GetModuleHandleW(null);
            _hwnd = CreateWindowExW(
                WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                OverlayWindowClassName,
                string.Empty,
                WS_POPUP,
                _originX - _width / 2,
                _originY - _height / 2,
                _width,
                _height,
                IntPtr.Zero,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
            {
                ReleaseGdiResources();
                return false;
            }

            _selfHandle = GCHandle.Alloc(this);
            SetWindowLongPtrW(_hwnd, GWLP_USERDATA, GCHandle.ToIntPtr(_selfHandle));

            if (_reducedMotion)
            {
                _animMode = OverlayAnimMode.None;
                _currentScale = 1.0;
                RenderScaledFrame(1.0);
                PresentSurface(_currentX, _currentY, AlphaActive, surfaceDirty: true);
            }
            else
            {
                _animMode = OverlayAnimMode.Pickup;
                _animStartTimestamp = Stopwatch.GetTimestamp();
                _animDurationMs = PickupDurationMs;
                _currentScale = 0.80;
                RenderScaledFrame(0.80);
                PresentSurface(_currentX, _currentY, 130, surfaceDirty: true);
                SetTimer(_hwnd, AnimationTimerId, 16, IntPtr.Zero);
            }

            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
            return true;
        }

        public void UpdatePositionAndEffect(int cursorX, int cursorY, DragDropEffects effect)
        {
            if (_destroyed || _hwnd == IntPtr.Zero)
                return;

            _currentX = cursorX;
            _currentY = cursorY;
            _targetAlpha = effect == DragDropEffects.None ? AlphaInactive : AlphaActive;

            if (_animMode == OverlayAnimMode.Pickup)
            {
                AdvanceAnimation();
            }
            else if (_animMode == OverlayAnimMode.None)
            {
                PresentSurface(_currentX, _currentY, _targetAlpha, surfaceDirty: false);
            }
        }

        public void BeginEndAnimation(bool dropped, Action onDestroyed)
        {
            _onDestroyed = onDestroyed;
            if (_destroyed || _hwnd == IntPtr.Zero)
            {
                _onDestroyed?.Invoke();
                _onDestroyed = null;
                return;
            }

            if (_reducedMotion)
            {
                DestroyImmediately();
                return;
            }

            _endStartX = _currentX;
            _endStartY = _currentY;
            _endStartAlpha = _lastPresentedAlpha > 0 ? _lastPresentedAlpha : _targetAlpha;
            _animStartTimestamp = Stopwatch.GetTimestamp();

            if (dropped)
            {
                _animMode = OverlayAnimMode.DropAbsorb;
                _animDurationMs = DropAbsorbDurationMs;
                _endTargetX = _currentX;
                _endTargetY = _currentY;
            }
            else
            {
                _animMode = OverlayAnimMode.SnapBack;
                _animDurationMs = SnapBackDurationMs;
                var dx = _originX - _currentX;
                var dy = _originY - _currentY;
                var dist = Math.Sqrt(dx * dx + dy * dy);
                const double maxTravel = 260.0;
                if (dist > maxTravel && dist > 1.0)
                {
                    var factor = maxTravel / dist;
                    _endTargetX = _currentX + dx * factor;
                    _endTargetY = _currentY + dy * factor;
                }
                else
                {
                    _endTargetX = _originX;
                    _endTargetY = _originY;
                }
            }

            SetTimer(_hwnd, AnimationTimerId, 16, IntPtr.Zero);
        }

        public void DestroyImmediately()
        {
            if (_destroyed)
                return;
            _destroyed = true;

            var hwnd = _hwnd;
            _hwnd = IntPtr.Zero;
            if (hwnd != IntPtr.Zero)
            {
                KillTimer(hwnd, AnimationTimerId);
                DestroyWindow(hwnd);
            }
            else
            {
                CleanupAfterDestroy();
            }
        }

        internal void OnTimer()
        {
            if (_destroyed || _hwnd == IntPtr.Zero)
                return;
            AdvanceAnimation();
        }

        internal void OnNcDestroy()
        {
            _destroyed = true;
            _hwnd = IntPtr.Zero;
            CleanupAfterDestroy();
        }

        private void AdvanceAnimation()
        {
            if (_animMode == OverlayAnimMode.None || _hwnd == IntPtr.Zero)
                return;

            var elapsedMs = Stopwatch.GetElapsedTime(_animStartTimestamp).TotalMilliseconds;
            var t = Math.Clamp(elapsedMs / _animDurationMs, 0.0, 1.0);
            var eased = 1.0 - Math.Pow(1.0 - t, 3.0); // EaseOutCubic

            switch (_animMode)
            {
                case OverlayAnimMode.Pickup:
                {
                    var scale = 0.80 + 0.20 * eased;
                    var alpha = (byte)Math.Clamp((int)Math.Round(130 + (_targetAlpha - 130) * eased), 0, 255);
                    _currentScale = scale;
                    RenderScaledFrame(scale);
                    PresentSurface(_currentX, _currentY, alpha, surfaceDirty: true);
                    if (t >= 1.0)
                    {
                        _animMode = OverlayAnimMode.None;
                        KillTimer(_hwnd, AnimationTimerId);
                    }
                    break;
                }
                case OverlayAnimMode.DropAbsorb:
                {
                    var scale = Math.Max(0.1, _currentScale * (1.0 - 0.28 * eased));
                    var alpha = (byte)Math.Clamp((int)Math.Round(_endStartAlpha * (1.0 - eased)), 0, 255);
                    RenderScaledFrame(scale);
                    PresentSurface((int)Math.Round(_endStartX), (int)Math.Round(_endStartY), alpha, surfaceDirty: true);
                    if (t >= 1.0)
                    {
                        KillTimer(_hwnd, AnimationTimerId);
                        DestroyImmediately();
                    }
                    break;
                }
                case OverlayAnimMode.SnapBack:
                {
                    var x = _endStartX + (_endTargetX - _endStartX) * eased;
                    var y = _endStartY + (_endTargetY - _endStartY) * eased;
                    var scale = Math.Max(0.1, _currentScale * (1.0 - 0.16 * eased));
                    var alpha = (byte)Math.Clamp((int)Math.Round(_endStartAlpha * (1.0 - eased)), 0, 255);
                    RenderScaledFrame(scale);
                    PresentSurface((int)Math.Round(x), (int)Math.Round(y), alpha, surfaceDirty: true);
                    if (t >= 1.0)
                    {
                        KillTimer(_hwnd, AnimationTimerId);
                        DestroyImmediately();
                    }
                    break;
                }
            }
        }

        private bool CreateBackingSurface()
        {
            var screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
                return false;

            try
            {
                _memDc = CreateCompatibleDC(screenDc);
                if (_memDc == IntPtr.Zero)
                    return false;

                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                        biWidth = _width,
                        biHeight = -_height, // Top-down DIB matching Avalonia row order
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = BI_RGB
                    }
                };

                _dibBitmap = CreateDIBSection(screenDc, ref bmi, DIB_RGB_COLORS, out _dibBits, IntPtr.Zero, 0);
                if (_dibBitmap == IntPtr.Zero || _dibBits == IntPtr.Zero)
                {
                    ReleaseGdiResources();
                    return false;
                }

                _oldBitmap = SelectObject(_memDc, _dibBitmap);
                return true;
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private void RenderScaledFrame(double scale)
        {
            if (_dibBits == IntPtr.Zero)
                return;

            var dst = (byte*)_dibBits;
            var totalBytes = _width * _height * 4;

            if (Math.Abs(scale - 1.0) < 0.002)
            {
                fixed (byte* src = _sourcePixels)
                    Buffer.MemoryCopy(src, dst, totalBytes, totalBytes);
                return;
            }

            NativeMemory.Clear(dst, (nuint)totalBytes);

            var invScale = 1.0 / Math.Max(0.05, scale);
            var halfW = _width * 0.5;
            var halfH = _height * 0.5;
            var stride = _width * 4;

            fixed (byte* src = _sourcePixels)
            {
                for (var y = 0; y < _height; y++)
                {
                    var sy = (y + 0.5 - halfH) * invScale + halfH - 0.5;
                    var y0 = (int)Math.Floor(sy);
                    var y1 = y0 + 1;
                    if (y1 < 0 || y0 >= _height)
                        continue;

                    var fy = sy - y0;
                    var wy0 = 1.0 - fy;
                    var wy1 = fy;
                    var cy0 = Math.Clamp(y0, 0, _height - 1);
                    var cy1 = Math.Clamp(y1, 0, _height - 1);
                    var row0 = src + cy0 * stride;
                    var row1 = src + cy1 * stride;
                    var dstRow = dst + y * stride;

                    for (var x = 0; x < _width; x++)
                    {
                        var sx = (x + 0.5 - halfW) * invScale + halfW - 0.5;
                        var x0 = (int)Math.Floor(sx);
                        var x1 = x0 + 1;
                        if (x1 < 0 || x0 >= _width)
                            continue;

                        var fx = sx - x0;
                        var wx0 = 1.0 - fx;
                        var wx1 = fx;
                        var cx0 = Math.Clamp(x0, 0, _width - 1) * 4;
                        var cx1 = Math.Clamp(x1, 0, _width - 1) * 4;

                        var w00 = wx0 * wy0;
                        var w10 = wx1 * wy0;
                        var w01 = wx0 * wy1;
                        var w11 = wx1 * wy1;

                        var pDst = dstRow + x * 4;
                        pDst[0] = (byte)(row0[cx0] * w00 + row0[cx1] * w10 + row1[cx0] * w01 + row1[cx1] * w11);
                        pDst[1] = (byte)(row0[cx0 + 1] * w00 + row0[cx1 + 1] * w10 + row1[cx0 + 1] * w01 + row1[cx1 + 1] * w11);
                        pDst[2] = (byte)(row0[cx0 + 2] * w00 + row0[cx1 + 2] * w10 + row1[cx0 + 2] * w01 + row1[cx1 + 2] * w11);
                        pDst[3] = (byte)(row0[cx0 + 3] * w00 + row0[cx1 + 3] * w10 + row1[cx0 + 3] * w01 + row1[cx1 + 3] * w11);
                    }
                }
            }
        }

        private void PresentSurface(int centerX, int centerY, byte alpha, bool surfaceDirty)
        {
            if (_hwnd == IntPtr.Zero || _memDc == IntPtr.Zero)
                return;

            var ptDst = new POINT { X = centerX - _width / 2, Y = centerY - _height / 2 };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = alpha,
                AlphaFormat = AC_SRC_ALPHA
            };
            _lastPresentedAlpha = alpha;

            if (surfaceDirty)
            {
                var size = new SIZE { cx = _width, cy = _height };
                var ptSrc = new POINT { X = 0, Y = 0 };
                UpdateLayeredWindow(_hwnd, IntPtr.Zero, ref ptDst, ref size, _memDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
            }
            else
            {
                UpdateLayeredWindowPosOnly(_hwnd, IntPtr.Zero, ref ptDst, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref blend, ULW_ALPHA);
            }
        }

        private void CleanupAfterDestroy()
        {
            ReleaseGdiResources();
            if (_selfHandle.IsAllocated)
                _selfHandle.Free();
            var cb = _onDestroyed;
            _onDestroyed = null;
            cb?.Invoke();
        }

        private void ReleaseGdiResources()
        {
            if (_memDc != IntPtr.Zero && _oldBitmap != IntPtr.Zero)
                SelectObject(_memDc, _oldBitmap);
            _oldBitmap = IntPtr.Zero;

            if (_dibBitmap != IntPtr.Zero)
                DeleteObject(_dibBitmap);
            _dibBitmap = IntPtr.Zero;
            _dibBits = IntPtr.Zero;

            if (_memDc != IntPtr.Zero)
                DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
        }
    }

    private static bool EnsureOverlayClassRegistered()
    {
        if (_overlayClassRegistered)
            return true;

        var hInstance = GetModuleHandleW(null);
        fixed (char* pClassName = OverlayWindowClassName)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                style = 0,
                lpfnWndProc = &OverlayWndProc,
                cbClsExtra = 0,
                cbWndExtra = 0,
                hInstance = hInstance,
                hIcon = IntPtr.Zero,
                hCursor = IntPtr.Zero,
                hbrBackground = IntPtr.Zero,
                lpszMenuName = null,
                lpszClassName = pClassName,
                hIconSm = IntPtr.Zero
            };
            var atom = RegisterClassExW(ref wc);
            if (atom != 0 || Marshal.GetLastWin32Error() == 1410 /* ERROR_CLASS_ALREADY_EXISTS */)
            {
                _overlayClassRegistered = true;
                return true;
            }
        }
        return false;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static IntPtr OverlayWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_NCHITTEST:
                return new IntPtr(HTTRANSPARENT);
            case WM_MOUSEACTIVATE:
                return new IntPtr(MA_NOACTIVATE);
            case WM_TIMER:
            {
                var ptr = GetWindowLongPtrW(hwnd, GWLP_USERDATA);
                if (ptr != IntPtr.Zero && GCHandle.FromIntPtr(ptr).Target is DragPreviewOverlay overlay)
                    overlay.OnTimer();
                return IntPtr.Zero;
            }
            case WM_NCDESTROY:
            {
                var ptr = GetWindowLongPtrW(hwnd, GWLP_USERDATA);
                SetWindowLongPtrW(hwnd, GWLP_USERDATA, IntPtr.Zero);
                if (ptr != IntPtr.Zero && GCHandle.FromIntPtr(ptr).Target is DragPreviewOverlay overlay)
                    overlay.OnNcDestroy();
                return DefWindowProcW(hwnd, msg, wParam, lParam);
            }
            default:
                return DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }

    // ── Win32 Structs & P/Invokes ──

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FORMATETC
    {
        public ushort cfFormat;
        public IntPtr ptd;
        public uint dwAspect;
        public int lindex;
        public uint tymed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STGMEDIUM
    {
        public uint tymed;
        public IntPtr unionmember;
        public IntPtr pUnkForRelease;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DROPFILES
    {
        public uint pFiles;
        public int ptX;
        public int ptY;
        public int fNC;
        public int fWide;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr> lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public char* lpszMenuName;
        public char* lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("ole32.dll")]
    private static extern int OleInitialize(IntPtr pvReserved);

    [DllImport("ole32.dll")]
    private static extern void OleUninitialize();

    [DllImport("ole32.dll")]
    private static extern int DoDragDrop(IntPtr pDataObj, IntPtr pDropSource, uint dwOKEffects, out uint pdwEffect);

    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM pmedium);

    [DllImport("shell32.dll")]
    private static extern int SHCreateStdEnumFmtEtc(uint cfmt, FORMATETC* afmt, void** ppenumFormatEtc);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern UIntPtr GlobalSize(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern UIntPtr SetTimer(IntPtr hWnd, IntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool KillTimer(IntPtr hWnd, IntPtr uIDEvent);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hwnd,
        IntPtr hdcDst,
        ref POINT pptDst,
        ref SIZE psize,
        IntPtr hdcSrc,
        ref POINT pptSrc,
        uint crKey,
        ref BLENDFUNCTION pblend,
        uint dwFlags);

    [DllImport("user32.dll", EntryPoint = "UpdateLayeredWindow", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindowPosOnly(
        IntPtr hwnd,
        IntPtr hdcDst,
        ref POINT pptDst,
        IntPtr psize,
        IntPtr hdcSrc,
        IntPtr pptSrc,
        uint crKey,
        ref BLENDFUNCTION pblend,
        uint dwFlags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BITMAPINFO pbmi,
        uint iUsage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint dwOffset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);
}
