using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using MacExplorer.Models;
using SkiaSharp;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// NativeAOT-safe Win32 Shell COM interop via direct vtable function pointers on dedicated STA workers:
/// - IShellItemImageFactory for system thumbnails and file/app icons
/// - IPropertyStore + PropSys for rich image/EXIF/video/audio/document metadata
/// - SHAssocEnumHandlers + AssocQueryStringW for registered Open-With applications
/// - ShellExecuteExW for native Windows Properties dialogs
/// </summary>
internal static unsafe class WindowsShellNative
{
    private const uint COINIT_APARTMENTTHREADED = 0x2;
    private const uint COINIT_DISABLE_OLE1DDE = 0x4;

    private const int SIIGBF_RESIZETOFIT = 0x00;
    private const int SIIGBF_BIGGERSIZEOK = 0x01;
    private const int SIIGBF_ICONONLY = 0x04;
    private const int SIIGBF_THUMBNAILONLY = 0x08;

    private const uint GPS_DEFAULT = 0x00000000;
    private const uint GPS_BESTEFFORT = 0x00000040;
    private const uint ASSOC_FILTER_RECOMMENDED = 0x00000001;
    private const uint ASSOCF_NONE = 0x00000000;
    private const uint ASSOCSTR_EXECUTABLE = 2;
    private const uint ASSOCSTR_FRIENDLYAPPNAME = 4;

    private const uint SEE_MASK_INVOKEIDLIST = 0x0000000C;
    private const int SW_SHOW = 5;

    private const ushort VT_EMPTY = 0;
    private const ushort VT_I4 = 3;
    private const ushort VT_R8 = 5;
    private const ushort VT_BOOL = 11;
    private const ushort VT_UI4 = 19;
    private const ushort VT_I8 = 20;
    private const ushort VT_UI8 = 21;
    private const ushort VT_LPWSTR = 31;
    private const ushort VT_FILETIME = 64;
    private const ushort VT_VECTOR = 0x1000;

    private static readonly Guid IID_IShellItemImageFactory = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");
    private static readonly Guid IID_IPropertyStore = new("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99");

    // Standard Windows Property System keys
    private static readonly PROPERTYKEY PKEY_Image_HorizontalSize = new(new Guid("6444048f-4c8b-11d1-8b70-080036b11a03"), 3);
    private static readonly PROPERTYKEY PKEY_Image_VerticalSize = new(new Guid("6444048f-4c8b-11d1-8b70-080036b11a03"), 4);
    private static readonly PROPERTYKEY PKEY_Image_HorizontalResolution = new(new Guid("6444048f-4c8b-11d1-8b70-080036b11a03"), 5);
    private static readonly PROPERTYKEY PKEY_Image_VerticalResolution = new(new Guid("6444048f-4c8b-11d1-8b70-080036b11a03"), 6);
    private static readonly PROPERTYKEY PKEY_Image_BitDepth = new(new Guid("6444048f-4c8b-11d1-8b70-080036b11a03"), 7);
    private static readonly PROPERTYKEY PKEY_Image_ColorSpace = new(new Guid("14b81da1-0135-4d31-96d9-6cbfc9671a99"), 40961);

    private static readonly PROPERTYKEY PKEY_Photo_CameraManufacturer = new(new Guid("14b81da1-0135-4d31-96d9-6cbfc9671a99"), 271);
    private static readonly PROPERTYKEY PKEY_Photo_CameraModel = new(new Guid("14b81da1-0135-4d31-96d9-6cbfc9671a99"), 272);
    private static readonly PROPERTYKEY PKEY_Photo_DateTaken = new(new Guid("14b81da1-0135-4d31-96d9-6cbfc9671a99"), 36867);
    private static readonly PROPERTYKEY PKEY_Photo_ExposureTime = new(new Guid("14b81da1-0135-4d31-96d9-6cbfc9671a99"), 33434);
    private static readonly PROPERTYKEY PKEY_Photo_FNumber = new(new Guid("14b81da1-0135-4d31-96d9-6cbfc9671a99"), 33437);
    private static readonly PROPERTYKEY PKEY_Photo_ISOSpeed = new(new Guid("14b81da1-0135-4d31-96d9-6cbfc9671a99"), 34855);
    private static readonly PROPERTYKEY PKEY_Photo_FocalLength = new(new Guid("14b81da1-0135-4d31-96d9-6cbfc9671a99"), 37386);
    private static readonly PROPERTYKEY PKEY_Photo_WhiteBalance = new(new Guid("ee3d3d8a-5381-4cfa-b13b-aaf66b5f4ec9"), 100);
    private static readonly PROPERTYKEY PKEY_Photo_Flash = new(new Guid("14b81da1-0135-4d31-96d9-6cbfc9671a99"), 37385);
    private static readonly PROPERTYKEY PKEY_Photo_ExposureProgram = new(new Guid("14b81da1-0135-4d31-96d9-6cbfc9671a99"), 34850);
    private static readonly PROPERTYKEY PKEY_Photo_MeteringMode = new(new Guid("14b81da1-0135-4d31-96d9-6cbfc9671a99"), 37383);
    private static readonly PROPERTYKEY PKEY_Photo_LensModel = new(new Guid("e1277516-2b5f-4869-89b1-2e585bd38b7a"), 100);

    private static readonly PROPERTYKEY PKEY_GPS_LatitudeDecimal = new(new Guid("0f55cde2-4f49-450d-92c1-dcd16301b1b7"), 100);
    private static readonly PROPERTYKEY PKEY_GPS_LongitudeDecimal = new(new Guid("4776cafa-bce4-4cb1-a23e-265e76d8eb11"), 100);
    private static readonly PROPERTYKEY PKEY_GPS_Altitude = new(new Guid("827edb4f-5b73-44a7-891d-fdffabead35b"), 100);

    private static readonly PROPERTYKEY PKEY_MIMEType = new(new Guid("0b63e350-9ccc-11d0-bcdb-00805fccce04"), 5);
    private static readonly PROPERTYKEY PKEY_Media_Duration = new(new Guid("64440490-4c8b-11d1-8b70-080036b11a03"), 3);
    private static readonly PROPERTYKEY PKEY_Video_FrameWidth = new(new Guid("64440491-4c8b-11d1-8b70-080036b11a03"), 3);
    private static readonly PROPERTYKEY PKEY_Video_FrameHeight = new(new Guid("64440491-4c8b-11d1-8b70-080036b11a03"), 4);
    private static readonly PROPERTYKEY PKEY_Video_EncodingBitrate = new(new Guid("64440491-4c8b-11d1-8b70-080036b11a03"), 8);
    private static readonly PROPERTYKEY PKEY_Video_FrameRate = new(new Guid("64440491-4c8b-11d1-8b70-080036b11a03"), 6);
    private static readonly PROPERTYKEY PKEY_Audio_EncodingBitrate = new(new Guid("64440490-4c8b-11d1-8b70-080036b11a03"), 4);
    private static readonly PROPERTYKEY PKEY_Audio_SampleRate = new(new Guid("64440490-4c8b-11d1-8b70-080036b11a03"), 5);
    private static readonly PROPERTYKEY PKEY_Audio_ChannelCount = new(new Guid("64440490-4c8b-11d1-8b70-080036b11a03"), 7);
    private static readonly PROPERTYKEY PKEY_Document_PageCount = new(new Guid("f29f85e0-4ff9-1068-ab91-08002b27b3d9"), 14);
    private static readonly PROPERTYKEY PKEY_Author = new(new Guid("f29f85e0-4ff9-1068-ab91-08002b27b3d9"), 4);
    private static readonly PROPERTYKEY PKEY_Title = new(new Guid("f29f85e0-4ff9-1068-ab91-08002b27b3d9"), 2);

    private static readonly StaWorkerPool StaPool = new(workerCount: 2);

    internal sealed record AssociatedAppInfo(string Name, string ExecutableOrId, string? IconPath, bool IsRecommended);

    internal sealed record ShellMetadataResult(string ContentType, ImageMetadata? ImageInfo);

    public static byte[]? TryExtractThumbnailOrIconPng(string path, int maxPixelSize, bool iconOnly = false, bool thumbnailOnly = false)
    {
        using var data = TryExtractThumbnailOrIconPngData(path, maxPixelSize, iconOnly, thumbnailOnly);
        return data?.ToArray();
    }

    internal static SKData? TryExtractThumbnailOrIconPngData(string path, int maxPixelSize, bool iconOnly = false, bool thumbnailOnly = false)
    {
        if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
            return null;

        var size = Math.Clamp(maxPixelSize, 16, 1024);
        return StaPool.Run(() => ExtractThumbnailOrIconPngDataCore(path, size, iconOnly, thumbnailOnly));
    }

    public static string? TryExtractIconBase64(string path, int maxPixelSize = 64)
    {
        var bytes = TryExtractThumbnailOrIconPng(path, maxPixelSize, iconOnly: true, thumbnailOnly: false);
        return bytes is { Length: > 0 } ? Convert.ToBase64String(bytes) : null;
    }

    /// <summary>
    /// Extracts a Shell item icon by arbitrary Shell parsing name (including UWP/MSIX AppsFolder AUMIDs
    /// such as shell:AppsFolder\Microsoft.WindowsTerminal_8wekyb3d8bbwe!App).
    /// </summary>
    public static byte[]? TryExtractShellParsingNameIconPng(string parsingName, int maxPixelSize = 64)
    {
        if (string.IsNullOrWhiteSpace(parsingName))
            return null;

        var size = Math.Clamp(maxPixelSize, 16, 512);
        using var data = StaPool.Run(() => ExtractThumbnailOrIconPngDataCore(parsingName, size, iconOnly: true, thumbnailOnly: false));
        return data?.ToArray();
    }

    /// <summary>
    /// Extracts the official Windows Terminal icon from the installed MSIX package via Windows Shell,
    /// falling back to a crisp vector Windows Terminal glyph if Windows Terminal is not installed.
    /// </summary>
    public static string? TryExtractWindowsTerminalIconBase64(int maxPixelSize = 64)
    {
        string[] aumids =
        [
            @"shell:AppsFolder\Microsoft.WindowsTerminal_8wekyb3d8bbwe!App",
            @"shell:AppsFolder\Microsoft.WindowsTerminalPreview_8wekyb3d8bbwe!App"
        ];

        foreach (var aumid in aumids)
        {
            var png = TryExtractShellParsingNameIconPng(aumid, maxPixelSize);
            if (png is { Length: > 0 })
                return Convert.ToBase64String(png);
        }

        var fallback = RenderFallbackWindowsTerminalIconPng(maxPixelSize);
        return fallback is { Length: > 0 } ? Convert.ToBase64String(fallback) : null;
    }

    /// <summary>
    /// Extracts the native Windows File Explorer default folder icon at the requested pixel size
    /// via IShellItemImageFactory on a clean regular directory.
    /// </summary>
    public static byte[]? TryExtractStockFolderIconPng(int maxPixelSize)
    {
        try
        {
            var probeDir = Path.Combine(MacExplorer.RuntimePaths.CacheDirectory, "shell-folder-probe");
            if (!Directory.Exists(probeDir))
                Directory.CreateDirectory(probeDir);

            return TryExtractThumbnailOrIconPng(probeDir, maxPixelSize, iconOnly: true, thumbnailOnly: false);
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? RenderFallbackWindowsTerminalIconPng(int size)
    {
        try
        {
            var s = Math.Clamp(size, 16, 256);
            using var surface = SKSurface.Create(new SKImageInfo(s, s, SKColorType.Bgra8888, SKAlphaType.Premul));
            var c = surface.Canvas;
            c.Clear(SKColors.Transparent);

            var pad = s * 0.08f;
            var rect = new SKRect(pad, pad, s - pad, s - pad);
            var radius = s * 0.14f;

            // Body
            using (var bgPaint = new SKPaint { Color = new SKColor(0x28, 0x28, 0x28), IsAntialias = true })
                c.DrawRoundRect(rect, radius, radius, bgPaint);

            // Top title strip
            c.Save();
            using var clipPath = new SKPath();
            clipPath.AddRoundRect(rect, radius, radius);
            c.ClipPath(clipPath, antialias: true);
            using (var topPaint = new SKPaint { Color = new SKColor(0x3D, 0x3D, 0x3D), IsAntialias = true })
                c.DrawRect(new SKRect(rect.Left, rect.Top, rect.Right, rect.Top + rect.Height * 0.28f), topPaint);
            c.Restore();

            // Prompt ">_"
            using var strokePaint = new SKPaint
            {
                Color = SKColors.White,
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = Math.Max(2f, s * 0.08f),
                StrokeCap = SKStrokeCap.Round,
                StrokeJoin = SKStrokeJoin.Round
            };
            using var chevron = new SKPath();
            chevron.MoveTo(s * 0.24f, s * 0.45f);
            chevron.LineTo(s * 0.42f, s * 0.60f);
            chevron.LineTo(s * 0.24f, s * 0.75f);
            c.DrawPath(chevron, strokePaint);
            c.DrawLine(s * 0.50f, s * 0.75f, s * 0.74f, s * 0.75f, strokePaint);

            using var img = surface.Snapshot();
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            return data?.ToArray();
        }
        catch
        {
            return null;
        }
    }

    public static ShellMetadataResult ReadPropertyStoreMetadata(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new ShellMetadataResult(string.Empty, null);

        return StaPool.Run(() => ReadPropertyStoreMetadataCore(path));
    }

    public static string? GetDefaultAppExePath(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return null;

        var ext = extension.StartsWith('.') ? extension : "." + extension;
        uint length = 0;
        var hr = AssocQueryStringW(ASSOCF_NONE, ASSOCSTR_EXECUTABLE, ext, "open", null, ref length);
        if (length == 0 || (hr != 0 && hr != 1)) // S_OK or S_FALSE (buffer size query)
            return null;

        var buffer = new char[length];
        hr = AssocQueryStringW(ASSOCF_NONE, ASSOCSTR_EXECUTABLE, ext, "open", buffer, ref length);
        if (hr != 0 || length <= 1)
            return null;

        var path = new string(buffer, 0, (int)length - 1).Trim().Trim('"');
        return string.IsNullOrWhiteSpace(path) ? null : path;
    }

    public static string? GetDefaultAppFriendlyName(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return null;

        var ext = extension.StartsWith('.') ? extension : "." + extension;
        uint length = 0;
        var hr = AssocQueryStringW(ASSOCF_NONE, ASSOCSTR_FRIENDLYAPPNAME, ext, "open", null, ref length);
        if (length == 0 || (hr != 0 && hr != 1))
            return null;

        var buffer = new char[length];
        hr = AssocQueryStringW(ASSOCF_NONE, ASSOCSTR_FRIENDLYAPPNAME, ext, "open", buffer, ref length);
        if (hr != 0 || length <= 1)
            return null;

        return new string(buffer, 0, (int)length - 1).Trim();
    }

    public static IReadOnlyList<AssociatedAppInfo> EnumerateAssociatedApps(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return [];

        var ext = extension.StartsWith('.') ? extension : "." + extension;
        return StaPool.Run(() => EnumerateAssociatedAppsCore(ext));
    }

    public static bool ShowPropertiesDialog(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        return StaPool.Run(() =>
        {
            var info = new SHELLEXECUTEINFOW
            {
                cbSize = Marshal.SizeOf<SHELLEXECUTEINFOW>(),
                fMask = SEE_MASK_INVOKEIDLIST,
                lpVerb = "properties",
                lpFile = path,
                nShow = SW_SHOW
            };
            return ShellExecuteExW(ref info);
        });
    }

    private static SKData? ExtractThumbnailOrIconPngDataCore(string path, int maxPixelSize, bool iconOnly, bool thumbnailOnly)
    {
        IntPtr factory = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        try
        {
            var iid = IID_IShellItemImageFactory;
            var hr = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory);
            if (hr < 0 || factory == IntPtr.Zero)
                return null;

            var flags = SIIGBF_RESIZETOFIT | SIIGBF_BIGGERSIZEOK;
            if (iconOnly) flags |= SIIGBF_ICONONLY;
            else if (thumbnailOnly) flags |= SIIGBF_THUMBNAILONLY;

            var vtable = *(IntPtr**)factory;
            var getImage = (delegate* unmanaged[Stdcall]<IntPtr, SIZE, int, IntPtr*, int>)vtable[3];
            var desired = new SIZE { cx = maxPixelSize, cy = maxPixelSize };
            hr = getImage(factory, desired, flags, &hBitmap);
            if (hr < 0 || hBitmap == IntPtr.Zero)
                return null;

            return HBitmapToPngData(hBitmap);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            ReleaseCom(factory);
        }
    }

    private static SKData? HBitmapToPngData(IntPtr hBitmap)
    {
        var bmp = default(BITMAP);
        if (GetObjectW(hBitmap, Marshal.SizeOf<BITMAP>(), ref bmp) == 0 || bmp.bmWidth <= 0 || bmp.bmHeight <= 0)
            return null;

        var width = bmp.bmWidth;
        var height = bmp.bmHeight;
        long totalBytes;
        try
        {
            totalBytes = checked((long)width * height * 4);
        }
        catch (OverflowException)
        {
            return null;
        }
        if (totalBytes <= 0 || totalBytes > MacExplorer.Services.BoundedImageDecoder.MaxWorkingBytes)
            return null;
        var stride = checked(width * 4);
        var byteCount = checked((int)totalBytes);
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        if (bitmap.RowBytes != stride)
            return null;

        var pixelPtr = bitmap.GetPixels();
        if (pixelPtr == IntPtr.Zero)
            return null;

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            }
        };

        var hdc = GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero)
            return null;

        try
        {
            var lines = GetDIBits(hdc, hBitmap, 0, (uint)height, (byte*)pixelPtr, ref bmi, 0);
            if (lines != height)
                return null;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, hdc);
        }

        // Some Shell thumbnail providers return 32bpp RGB with alpha=0 across all pixels.
        var pixels = new Span<byte>((void*)pixelPtr, byteCount);
        RepairShellAlpha(pixels);

        bitmap.NotifyPixelsChanged();
        bitmap.SetImmutable();
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(SKEncodedImageFormat.Png, 90);
    }

    internal static void RepairShellAlpha(Span<byte> pixels)
    {
        for (var i = 3; i < pixels.Length; i += 4)
            if (pixels[i] != 0) return;
        for (var i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;
    }

    private static ShellMetadataResult ReadPropertyStoreMetadataCore(string path)
    {
        IntPtr store = IntPtr.Zero;
        try
        {
            var iid = IID_IPropertyStore;
            var hr = SHGetPropertyStoreFromParsingName(path, IntPtr.Zero, GPS_DEFAULT | GPS_BESTEFFORT, ref iid, out store);
            if (hr < 0 || store == IntPtr.Zero)
                return new ShellMetadataResult(string.Empty, null);

            var contentType = ReadDisplayString(store, PKEY_MIMEType) ?? string.Empty;
            var pixelWidth = (int)(ReadUInt32(store, PKEY_Image_HorizontalSize) ?? ReadUInt32(store, PKEY_Video_FrameWidth) ?? 0);
            var pixelHeight = (int)(ReadUInt32(store, PKEY_Image_VerticalSize) ?? ReadUInt32(store, PKEY_Video_FrameHeight) ?? 0);
            var dpiWidth = (int)Math.Round(ReadDouble(store, PKEY_Image_HorizontalResolution) ?? 0);
            var dpiHeight = (int)Math.Round(ReadDouble(store, PKEY_Image_VerticalResolution) ?? 0);
            var bitsPerSample = (int)(ReadUInt32(store, PKEY_Image_BitDepth) ?? 0);
            var colorSpace = ReadDisplayString(store, PKEY_Image_ColorSpace) ?? string.Empty;

            var cameraMake = ReadDisplayString(store, PKEY_Photo_CameraManufacturer) ?? string.Empty;
            var cameraModel = ReadDisplayString(store, PKEY_Photo_CameraModel) ?? string.Empty;
            var lensModel = ReadDisplayString(store, PKEY_Photo_LensModel) ?? string.Empty;
            var focalLength = ReadDisplayString(store, PKEY_Photo_FocalLength) ?? string.Empty;
            var aperture = ReadDisplayString(store, PKEY_Photo_FNumber) ?? string.Empty;
            var exposureTime = ReadDisplayString(store, PKEY_Photo_ExposureTime) ?? string.Empty;
            var isoSpeed = ReadDisplayString(store, PKEY_Photo_ISOSpeed) ?? string.Empty;
            var whiteBalance = ReadDisplayString(store, PKEY_Photo_WhiteBalance) ?? string.Empty;
            var flash = ReadDisplayString(store, PKEY_Photo_Flash) ?? string.Empty;
            var exposureProgram = ReadDisplayString(store, PKEY_Photo_ExposureProgram) ?? string.Empty;
            var meteringMode = ReadDisplayString(store, PKEY_Photo_MeteringMode) ?? string.Empty;
            var dateTaken = ReadDateTime(store, PKEY_Photo_DateTaken);
            var latitude = ReadDouble(store, PKEY_GPS_LatitudeDecimal) ?? 0;
            var longitude = ReadDouble(store, PKEY_GPS_LongitudeDecimal) ?? 0;
            var altitude = ReadDisplayString(store, PKEY_GPS_Altitude) ?? string.Empty;

            var allProps = new Dictionary<string, string>(StringComparer.Ordinal);
            AddFormattedProperty(store, allProps, "System.Media.Duration", PKEY_Media_Duration);
            AddFormattedProperty(store, allProps, "System.Video.FrameWidth", PKEY_Video_FrameWidth);
            AddFormattedProperty(store, allProps, "System.Video.FrameHeight", PKEY_Video_FrameHeight);
            AddFormattedProperty(store, allProps, "System.Video.EncodingBitrate", PKEY_Video_EncodingBitrate);
            AddFormattedProperty(store, allProps, "System.Video.FrameRate", PKEY_Video_FrameRate);
            AddFormattedProperty(store, allProps, "System.Audio.EncodingBitrate", PKEY_Audio_EncodingBitrate);
            AddFormattedProperty(store, allProps, "System.Audio.SampleRate", PKEY_Audio_SampleRate);
            AddFormattedProperty(store, allProps, "System.Audio.ChannelCount", PKEY_Audio_ChannelCount);
            AddFormattedProperty(store, allProps, "System.Document.PageCount", PKEY_Document_PageCount);
            AddFormattedProperty(store, allProps, "System.Author", PKEY_Author);
            AddFormattedProperty(store, allProps, "System.Title", PKEY_Title);

            if (pixelWidth > 0 && pixelHeight > 0)
            {
                allProps["PixelWidth"] = pixelWidth.ToString(CultureInfo.InvariantCulture);
                allProps["PixelHeight"] = pixelHeight.ToString(CultureInfo.InvariantCulture);
            }
            if (!string.IsNullOrEmpty(cameraMake)) allProps["CameraMake"] = cameraMake;
            if (!string.IsNullOrEmpty(cameraModel)) allProps["CameraModel"] = cameraModel;

            var hasImageOrMedia = pixelWidth > 0 || pixelHeight > 0
                || !string.IsNullOrEmpty(cameraMake) || !string.IsNullOrEmpty(cameraModel)
                || dateTaken.HasValue || allProps.Count > 0;

            var imageInfo = hasImageOrMedia
                ? new ImageMetadata
                {
                    PixelWidth = pixelWidth,
                    PixelHeight = pixelHeight,
                    DpiWidth = dpiWidth,
                    DpiHeight = dpiHeight,
                    BitsPerSample = bitsPerSample,
                    ColorSpace = colorSpace,
                    CameraMake = cameraMake,
                    CameraModel = cameraModel,
                    LensModel = lensModel,
                    FocalLength = focalLength,
                    Aperture = aperture,
                    ExposureTime = exposureTime,
                    IsoSpeed = isoSpeed,
                    WhiteBalance = whiteBalance,
                    Flash = flash,
                    ExposureProgram = exposureProgram,
                    MeteringMode = meteringMode,
                    PhotoTakenDate = dateTaken,
                    Latitude = latitude,
                    Longitude = longitude,
                    Altitude = altitude,
                    AllProperties = allProps,
                    XmpOnlyFields = MacExplorer.Services.Impl.ImageMetadataSourceDetector.DetectXmpOnlyFields(path)
                }
                : null;

            return new ShellMetadataResult(contentType, imageInfo);
        }
        catch
        {
            return new ShellMetadataResult(string.Empty, null);
        }
        finally
        {
            ReleaseCom(store);
        }
    }

    private static void AddFormattedProperty(IntPtr store, Dictionary<string, string> target, string keyName, PROPERTYKEY key)
    {
        var value = ReadDisplayString(store, key);
        if (!string.IsNullOrWhiteSpace(value))
            target[keyName] = value;
    }

    private static bool TryGetPropVariant(IntPtr store, PROPERTYKEY key, out PROPVARIANT pv)
    {
        var local = default(PROPVARIANT);
        var vtable = *(IntPtr**)store;
        var getValue = (delegate* unmanaged[Stdcall]<IntPtr, PROPERTYKEY*, PROPVARIANT*, int>)vtable[5];
        var hr = getValue(store, &key, &local);
        pv = local;
        return hr >= 0 && local.vt != VT_EMPTY;
    }

    private static string? ReadDisplayString(IntPtr store, PROPERTYKEY key)
    {
        if (!TryGetPropVariant(store, key, out var pv))
            return null;
        try
        {
            if (pv.vt == VT_LPWSTR && pv.ptrVal != IntPtr.Zero)
                return Marshal.PtrToStringUni(pv.ptrVal)?.Trim();

            var hr = PSFormatForDisplayAlloc(ref key, ref pv, 0, out var psz);
            if (hr >= 0 && psz != IntPtr.Zero)
            {
                try
                {
                    var text = Marshal.PtrToStringUni(psz)?.Trim();
                    return string.IsNullOrWhiteSpace(text) ? null : text;
                }
                finally
                {
                    CoTaskMemFree(psz);
                }
            }
            return null;
        }
        finally
        {
            PropVariantClear(ref pv);
        }
    }

    private static uint? ReadUInt32(IntPtr store, PROPERTYKEY key)
    {
        if (!TryGetPropVariant(store, key, out var pv))
            return null;
        try
        {
            return pv.vt switch
            {
                VT_UI4 => (uint)(ulong)pv.ptrVal,
                VT_I4 => (int)(long)pv.ptrVal >= 0 ? (uint)(int)(long)pv.ptrVal : null,
                VT_UI8 => (ulong)pv.ptrVal <= uint.MaxValue ? (uint)(ulong)pv.ptrVal : null,
                VT_I8 => (long)pv.ptrVal >= 0 && (long)pv.ptrVal <= uint.MaxValue ? (uint)(long)pv.ptrVal : null,
                _ => null
            };
        }
        finally
        {
            PropVariantClear(ref pv);
        }
    }

    private static double? ReadDouble(IntPtr store, PROPERTYKEY key)
    {
        if (!TryGetPropVariant(store, key, out var pv))
            return null;
        try
        {
            return pv.vt switch
            {
                VT_R8 => BitConverter.Int64BitsToDouble((long)pv.ptrVal),
                VT_UI4 => (uint)(ulong)pv.ptrVal,
                VT_I4 => (int)(long)pv.ptrVal,
                _ => null
            };
        }
        finally
        {
            PropVariantClear(ref pv);
        }
    }

    private static DateTime? ReadDateTime(IntPtr store, PROPERTYKEY key)
    {
        if (!TryGetPropVariant(store, key, out var pv))
            return null;
        try
        {
            if (pv.vt == VT_FILETIME)
            {
                var fileTime = (long)pv.ptrVal;
                if (fileTime > 0)
                    return DateTime.FromFileTime(fileTime);
            }
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            PropVariantClear(ref pv);
        }
    }

    private static IReadOnlyList<AssociatedAppInfo> EnumerateAssociatedAppsCore(string extension)
    {
        IntPtr enumHandlers = IntPtr.Zero;
        var results = new List<AssociatedAppInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var hr = SHAssocEnumHandlers(extension, ASSOC_FILTER_RECOMMENDED, out enumHandlers);
            if (hr < 0 || enumHandlers == IntPtr.Zero)
                return results;

            var enumVtable = *(IntPtr**)enumHandlers;
            var next = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, uint*, int>)enumVtable[3];

            while (results.Count < 32)
            {
                IntPtr handler = IntPtr.Zero;
                uint fetched = 0;
                if (next(enumHandlers, 1, &handler, &fetched) != 0 || fetched == 0 || handler == IntPtr.Zero)
                    break;

                try
                {
                    var vtable = *(IntPtr**)handler;
                    var getName = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtable[3];
                    var getUiName = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtable[4];
                    var getIconLoc = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int*, int>)vtable[5];
                    var isRecommended = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtable[6];

                    var execPath = ReadCoTaskString(getName, handler);
                    var uiName = ReadCoTaskString(getUiName, handler);
                    IntPtr iconPtr = IntPtr.Zero;
                    int iconIndex = 0;
                    string? iconPath = null;
                    if (getIconLoc(handler, &iconPtr, &iconIndex) >= 0 && iconPtr != IntPtr.Zero)
                    {
                        try { iconPath = Marshal.PtrToStringUni(iconPtr); }
                        finally { CoTaskMemFree(iconPtr); }
                    }

                    var id = !string.IsNullOrWhiteSpace(execPath) ? execPath! : uiName;
                    if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                        continue;

                    var displayName = !string.IsNullOrWhiteSpace(uiName)
                        ? uiName!
                        : Path.GetFileNameWithoutExtension(id);

                    // Prefer real executable path for icon extraction when iconPath is an indirect resource string (@{...})
                    var resolvedIconPath = !string.IsNullOrWhiteSpace(execPath) && File.Exists(execPath)
                        ? execPath
                        : (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath) ? iconPath : null);

                    results.Add(new AssociatedAppInfo(
                        displayName,
                        id,
                        resolvedIconPath,
                        isRecommended(handler) == 0));
                }
                finally
                {
                    ReleaseCom(handler);
                }
            }
        }
        catch
        {
            // Ignore Shell COM failures for unregistered extensions.
        }
        finally
        {
            ReleaseCom(enumHandlers);
        }

        return results;
    }

    private static string? ReadCoTaskString(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int> fn, IntPtr instance)
    {
        IntPtr ptr = IntPtr.Zero;
        if (fn(instance, &ptr) < 0 || ptr == IntPtr.Zero)
            return null;
        try { return Marshal.PtrToStringUni(ptr)?.Trim(); }
        finally { CoTaskMemFree(ptr); }
    }

    private static void ReleaseCom(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return;
        var vtable = *(IntPtr**)ptr;
        var release = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtable[2];
        release(ptr);
    }

    private sealed class StaWorkerPool
    {
        private readonly BlockingCollection<Action> _queue = new(boundedCapacity: 256);

        public StaWorkerPool(int workerCount)
        {
            for (var i = 0; i < workerCount; i++)
            {
                var thread = new Thread(WorkerLoop)
                {
                    Name = $"MExplorer.WinShellSTA.{i}",
                    IsBackground = true
                };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
            }
        }

        public T Run<T>(Func<T> work)
        {
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA
                && Thread.CurrentThread.Name?.StartsWith("MExplorer.WinShellSTA", StringComparison.Ordinal) == true)
            {
                return work();
            }

            using var done = new ManualResetEventSlim(false);
            T result = default!;
            Exception? error = null;

            _queue.Add(() =>
            {
                try { result = work(); }
                catch (Exception ex) { error = ex; }
                finally { done.Set(); }
            });

            done.Wait();
            if (error != null) throw error;
            return result;
        }

        private void WorkerLoop()
        {
            var hr = CoInitializeEx(IntPtr.Zero, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE);
            try
            {
                foreach (var item in _queue.GetConsumingEnumerable())
                {
                    try { item(); }
                    catch { }
                }
            }
            finally
            {
                if (hr >= 0) CoUninitialize();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;

        public PROPERTYKEY(Guid fmtid, uint pid)
        {
            this.fmtid = fmtid;
            this.pid = pid;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr ptrVal;
        public IntPtr extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFOW
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public string? lpVerb;
        public string? lpFile;
        public string? lpParameters;
        public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIconOrMonitor;
        public IntPtr hProcess;
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string pszPath, IntPtr pbc, ref Guid riid, out IntPtr ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetPropertyStoreFromParsingName(string pszPath, IntPtr pbc, uint flags, ref Guid riid, out IntPtr ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHAssocEnumHandlers(string pszExtra, uint afFilter, out IntPtr ppEnumHandler);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteExW(ref SHELLEXECUTEINFOW lpExecInfo);

    [DllImport("propsys.dll", CharSet = CharSet.Unicode)]
    private static extern int PSFormatForDisplayAlloc(ref PROPERTYKEY propkey, ref PROPVARIANT propvar, int pdfFlags, out IntPtr ppszDisplay);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryStringW(
        uint flags,
        uint str,
        string pszAssoc,
        string? pszExtra,
        [Out] char[]? pszOut,
        ref uint pcchOut);

    [DllImport("gdi32.dll")]
    private static extern int GetObjectW(IntPtr hgdiobj, int cbBuffer, ref BITMAP lpvObject);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        IntPtr hdc,
        IntPtr hbm,
        uint start,
        uint cLines,
        byte* lpvBits,
        ref BITMAPINFO lpbmi,
        uint usage);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
}
