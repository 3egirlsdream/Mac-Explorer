using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using SkiaSharp;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// Win32 system clipboard interop supporting CF_HDROP + Preferred DropEffect (Copy/Cut),
/// CF_UNICODETEXT, PNG / CF_DIB images, and zero-allocation GetClipboardSequenceNumber polling.
/// </summary>
internal static class WindowsClipboardNative
{
    private const uint CF_UNICODETEXT = 13;
    private const uint CF_DIB = 8;
    private const uint CF_HDROP = 15;
    private const uint CF_DIBV5 = 17;

    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint GMEM_ZEROINIT = 0x0040;
    private const uint GHND = GMEM_MOVEABLE | GMEM_ZEROINIT;

    private const uint DROPEFFECT_COPY = 1;
    private const uint DROPEFFECT_MOVE = 2;

    private static readonly Lazy<uint> PreferredDropEffectFormat = new(() => RegisterClipboardFormatW("Preferred DropEffect"));
    private static readonly Lazy<uint> PngFormat = new(() => RegisterClipboardFormatW("PNG"));

    public static uint GetSequenceNumber() => GetClipboardSequenceNumber();

    public static bool HasFiles() => IsClipboardFormatAvailable(CF_HDROP);

    public static bool HasImage()
    {
        var pngFmt = PngFormat.Value;
        return (pngFmt != 0 && IsClipboardFormatAvailable(pngFmt))
            || IsClipboardFormatAvailable(CF_DIB)
            || IsClipboardFormatAvailable(CF_DIBV5);
    }

    public static bool TryWriteFiles(IReadOnlyList<string> paths, bool isCut)
    {
        if (paths.Count == 0)
            return false;

        if (!TryOpenClipboard())
            return false;

        try
        {
            if (!EmptyClipboard())
                return false;

            // 1. Write CF_HDROP (DROPFILES header + double-null UTF-16LE paths)
            var hDrop = BuildDropFilesHandle(paths);
            if (hDrop == IntPtr.Zero)
                return false;

            if (SetClipboardData(CF_HDROP, hDrop) == IntPtr.Zero)
            {
                GlobalFree(hDrop);
                return false;
            }

            // 2. Write Preferred DropEffect (DROPEFFECT_MOVE for Cut, DROPEFFECT_COPY for Copy)
            var dropEffectFmt = PreferredDropEffectFormat.Value;
            if (dropEffectFmt != 0)
            {
                var hEffect = AllocBytes(BitConverter.GetBytes(isCut ? DROPEFFECT_MOVE : DROPEFFECT_COPY));
                if (hEffect != IntPtr.Zero && SetClipboardData(dropEffectFmt, hEffect) == IntPtr.Zero)
                    GlobalFree(hEffect);
            }

            // 3. Also write CF_UNICODETEXT for convenient path pasting into editors/terminals
            var textHandle = AllocUnicodeString(string.Join("\r\n", paths));
            if (textHandle != IntPtr.Zero && SetClipboardData(CF_UNICODETEXT, textHandle) == IntPtr.Zero)
                GlobalFree(textHandle);

            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static bool TryWriteText(string text)
    {
        if (!TryOpenClipboard())
            return false;

        try
        {
            if (!EmptyClipboard())
                return false;

            var handle = AllocUnicodeString(text ?? string.Empty);
            if (handle == IntPtr.Zero)
                return false;

            if (SetClipboardData(CF_UNICODETEXT, handle) == IntPtr.Zero)
            {
                GlobalFree(handle);
                return false;
            }

            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static bool TryWritePngImage(byte[] pngBytes)
    {
        if (pngBytes == null || pngBytes.Length == 0)
            return false;

        byte[]? dibBytes = ConvertPngToDib(pngBytes);

        if (!TryOpenClipboard())
            return false;

        try
        {
            if (!EmptyClipboard())
                return false;

            var wrote = false;

            var pngFmt = PngFormat.Value;
            if (pngFmt != 0)
            {
                var hPng = AllocBytes(pngBytes);
                if (hPng != IntPtr.Zero)
                {
                    if (SetClipboardData(pngFmt, hPng) != IntPtr.Zero)
                        wrote = true;
                    else
                        GlobalFree(hPng);
                }
            }

            if (dibBytes is { Length: > 0 })
            {
                var hDib = AllocBytes(dibBytes);
                if (hDib != IntPtr.Zero)
                {
                    if (SetClipboardData(CF_DIB, hDib) != IntPtr.Zero)
                        wrote = true;
                    else
                        GlobalFree(hDib);
                }
            }

            return wrote;
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static bool TryReadFiles(out string[] paths, out bool isCut)
    {
        paths = [];
        isCut = false;

        if (!IsClipboardFormatAvailable(CF_HDROP))
            return false;

        if (!TryOpenClipboard())
            return false;

        try
        {
            var hDrop = GetClipboardData(CF_HDROP);
            if (hDrop == IntPtr.Zero)
                return false;

            var count = DragQueryFileW(hDrop, 0xFFFFFFFF, null, 0);
            if (count == 0)
                return false;

            var list = new List<string>((int)Math.Min(count, 10000));
            for (uint i = 0; i < count; i++)
            {
                var chars = DragQueryFileW(hDrop, i, null, 0);
                if (chars == 0) continue;
                var buffer = new char[chars + 1];
                var copied = DragQueryFileW(hDrop, i, buffer, (uint)buffer.Length);
                if (copied > 0)
                    list.Add(new string(buffer, 0, (int)copied));
            }

            if (list.Count == 0)
                return false;

            var dropEffectFmt = PreferredDropEffectFormat.Value;
            if (dropEffectFmt != 0 && IsClipboardFormatAvailable(dropEffectFmt))
            {
                var hEffect = GetClipboardData(dropEffectFmt);
                if (hEffect != IntPtr.Zero)
                {
                    var ptr = GlobalLock(hEffect);
                    if (ptr != IntPtr.Zero)
                    {
                        try
                        {
                            var effect = (uint)Marshal.ReadInt32(ptr);
                            isCut = (effect & DROPEFFECT_MOVE) != 0 && (effect & DROPEFFECT_COPY) == 0;
                        }
                        finally
                        {
                            GlobalUnlock(hEffect);
                        }
                    }
                }
            }

            paths = list.ToArray();
            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static string? TryReadText()
    {
        if (!IsClipboardFormatAvailable(CF_UNICODETEXT))
            return null;

        if (!TryOpenClipboard())
            return null;

        try
        {
            var handle = GetClipboardData(CF_UNICODETEXT);
            if (handle == IntPtr.Zero)
                return null;

            var ptr = GlobalLock(handle);
            if (ptr == IntPtr.Zero)
                return null;

            try
            {
                return Marshal.PtrToStringUni(ptr);
            }
            finally
            {
                GlobalUnlock(handle);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static byte[]? TryReadImageAsPng()
    {
        if (!TryOpenClipboard())
            return null;

        try
        {
            var pngFmt = PngFormat.Value;
            if (pngFmt != 0 && IsClipboardFormatAvailable(pngFmt))
            {
                var rawPng = ReadHandleBytes(GetClipboardData(pngFmt));
                if (rawPng is { Length: > 0 })
                    return rawPng;
            }

            if (IsClipboardFormatAvailable(CF_DIB))
            {
                var dib = ReadHandleBytes(GetClipboardData(CF_DIB));
                if (dib is { Length: >= 40 })
                    return ConvertDibToPng(dib);
            }

            if (IsClipboardFormatAvailable(CF_DIBV5))
            {
                var dib = ReadHandleBytes(GetClipboardData(CF_DIBV5));
                if (dib is { Length: >= 40 })
                    return ConvertDibToPng(dib);
            }

            return null;
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static bool TryOpenClipboard()
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
                return true;
            Thread.Sleep(10);
        }
        return false;
    }

    private static IntPtr BuildDropFilesHandle(IReadOnlyList<string> paths)
    {
        var sb = new StringBuilder();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            sb.Append(path).Append('\0');
        }
        sb.Append('\0');

        var pathBytes = Encoding.Unicode.GetBytes(sb.ToString());
        var headerSize = Marshal.SizeOf<DROPFILES>();
        var totalSize = headerSize + pathBytes.Length;

        var hGlobal = GlobalAlloc(GHND, (nuint)totalSize);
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
            Marshal.Copy(pathBytes, 0, ptr + headerSize, pathBytes.Length);
            return hGlobal;
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
    }

    private static IntPtr AllocUnicodeString(string text)
    {
        var bytes = Encoding.Unicode.GetBytes(text + "\0");
        return AllocBytes(bytes);
    }

    private static IntPtr AllocBytes(byte[] bytes)
    {
        var hGlobal = GlobalAlloc(GHND, (nuint)bytes.Length);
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
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            return hGlobal;
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
    }

    private static byte[]? ReadHandleBytes(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
            return null;

        var size = (long)GlobalSize(handle);
        if (size <= 0 || size > 128L * 1024 * 1024)
            return null;

        var ptr = GlobalLock(handle);
        if (ptr == IntPtr.Zero)
            return null;

        try
        {
            var bytes = new byte[size];
            Marshal.Copy(ptr, bytes, 0, (int)size);
            return bytes;
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    private static byte[]? ConvertPngToDib(byte[] pngBytes)
    {
        try
        {
            using var bitmap = SKBitmap.Decode(pngBytes);
            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
                return null;

            using var bgra = new SKBitmap(new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
            if (!bitmap.CopyTo(bgra, SKColorType.Bgra8888))
                return null;

            var width = bgra.Width;
            var height = bgra.Height;
            var stride = width * 4;
            var pixelBytesLength = stride * height;
            var dib = new byte[40 + pixelBytesLength];

            // BITMAPINFOHEADER (40 bytes), bottom-up positive biHeight for maximum Win32 app compatibility
            BitConverter.TryWriteBytes(dib.AsSpan(0, 4), 40);
            BitConverter.TryWriteBytes(dib.AsSpan(4, 4), width);
            BitConverter.TryWriteBytes(dib.AsSpan(8, 4), height);
            BitConverter.TryWriteBytes(dib.AsSpan(12, 2), (short)1);
            BitConverter.TryWriteBytes(dib.AsSpan(14, 2), (short)32);
            BitConverter.TryWriteBytes(dib.AsSpan(16, 4), 0); // BI_RGB
            BitConverter.TryWriteBytes(dib.AsSpan(20, 4), pixelBytesLength);

            var srcPtr = bgra.GetPixels();
            for (var y = 0; y < height; y++)
            {
                var srcRow = srcPtr + (height - 1 - y) * bgra.RowBytes;
                Marshal.Copy(srcRow, dib, 40 + y * stride, stride);
            }

            return dib;
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? ConvertDibToPng(byte[] dib)
    {
        try
        {
            var headerSize = BitConverter.ToInt32(dib, 0);
            if (headerSize < 40 || headerSize > dib.Length)
                return null;

            var bitCount = BitConverter.ToInt16(dib, 14);
            var compression = BitConverter.ToInt32(dib, 16);
            var clrUsed = BitConverter.ToInt32(dib, 32);

            var paletteBytes = 0;
            if (bitCount <= 8)
                paletteBytes = (clrUsed > 0 ? clrUsed : (1 << bitCount)) * 4;
            else if (compression == 3 && headerSize == 40) // BI_BITFIELDS
                paletteBytes = 12;

            var pixelOffset = 14 + headerSize + paletteBytes;
            var bmp = new byte[14 + dib.Length];
            bmp[0] = (byte)'B';
            bmp[1] = (byte)'M';
            BitConverter.TryWriteBytes(bmp.AsSpan(2, 4), bmp.Length);
            BitConverter.TryWriteBytes(bmp.AsSpan(10, 4), pixelOffset);
            Buffer.BlockCopy(dib, 0, bmp, 14, dib.Length);

            using var bitmap = SKBitmap.Decode(bmp);
            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
                return null;

            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            return data?.ToArray();
        }
        catch
        {
            return null;
        }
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

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(IntPtr hDrop, uint iFile, [Out] char[]? lpszFile, uint cch);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint GlobalSize(IntPtr hMem);
}
