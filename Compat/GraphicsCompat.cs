using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Avalonia
{
    public readonly record struct Thickness(double Left, double Top, double Right, double Bottom)
    {
        public Thickness(double uniform) : this(uniform, uniform, uniform, uniform) { }
        public Thickness(double horizontal, double vertical) : this(horizontal, vertical, horizontal, vertical) { }
        public static readonly Thickness Zero = new(0);
        public AwAUI.Platform.Thickness ToAw() => new((float)Left, (float)Top, (float)Right, (float)Bottom);
    }

    public readonly record struct CornerRadius(double TopLeft, double TopRight, double BottomRight, double BottomLeft)
    {
        public CornerRadius(double uniform) : this(uniform, uniform, uniform, uniform) { }
        public bool IsUniform => TopLeft == TopRight && TopRight == BottomRight && BottomRight == BottomLeft;
    }

    public readonly record struct Point(double X, double Y)
    {
        public AwAUI.Point ToAw() => new((float)X, (float)Y);
    }

    public readonly record struct Size(double Width, double Height)
    {
        public static readonly Size Empty = new(0, 0);
        public static readonly Size Infinity = new(double.PositiveInfinity, double.PositiveInfinity);
        public AwAUI.Size ToAw() => new((float)Width, (float)Height);
    }

    public readonly record struct Rect(double X, double Y, double Width, double Height)
    {
        public Rect(Point origin, Size size) : this(origin.X, origin.Y, size.Width, size.Height) { }
        public Rect(Size size) : this(0, 0, size.Width, size.Height) { }
        public double Left => X;
        public double Top => Y;
        public double Right => X + Width;
        public double Bottom => Y + Height;
        public Point Position => new(X, Y);
        public Size Size => new(Width, Height);
        public bool Contains(Point p) => p.X >= X && p.X <= Right && p.Y >= Y && p.Y <= Bottom;
        public bool Intersects(Rect other) => Left < other.Right && Right > other.Left && Top < other.Bottom && Bottom > other.Top;
        public AwAUI.Rect ToAw() => new((float)X, (float)Y, (float)Width, (float)Height);
    }

    public readonly record struct PixelSize(int Width, int Height)
    {
        public static readonly PixelSize Empty = new(0, 0);
        public AwAUI.PixelSize ToAw() => new(Width, Height);
    }

    public readonly record struct PixelPoint(int X, int Y);
    public readonly record struct PixelRect(int X, int Y, int Width, int Height);
    public readonly record struct Vector(double X, double Y);
    public readonly record struct RelativePoint(Point Point, RelativeUnit Unit)
    {
        public static readonly RelativePoint TopLeft = new(new Point(0, 0), RelativeUnit.Relative);
        public static readonly RelativePoint Center = new(new Point(0.5, 0.5), RelativeUnit.Relative);
    }
    public enum RelativeUnit { Relative, Absolute }
}

namespace Avalonia.Layout
{
    public enum HorizontalAlignment { Stretch, Left, Center, Right }
    public enum VerticalAlignment { Stretch, Top, Center, Bottom }
    public enum Orientation { Horizontal, Vertical }
}

namespace Avalonia.Media
{
    public readonly record struct Color(byte A, byte R, byte G, byte B)
    {
        public static Color FromArgb(byte a, byte r, byte g, byte b) => new(a, r, g, b);
        public static Color FromRgb(byte r, byte g, byte b) => new(255, r, g, b);
        public static Color FromUInt32(uint argb) => new((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        public uint ToUInt32() => ((uint)A << 24) | ((uint)R << 16) | ((uint)G << 8) | B;
        public AwAUI.Color ToAw() => AwAUI.Color.FromRgba(R, G, B, A);
        public override string ToString() => A == 255 ? $"#{R:X2}{G:X2}{B:X2}" : $"#{A:X2}{R:X2}{G:X2}{B:X2}";

        public static Color Parse(string s)
        {
            if (TryParse(s, out var c)) return c;
            return Colors.Transparent;
        }

        public static bool TryParse(string? s, out Color color)
        {
            color = Colors.Transparent;
            if (string.IsNullOrWhiteSpace(s)) return false;
            var span = s.AsSpan().Trim();
            if (span.StartsWith("#")) span = span[1..];
            if (span.Length == 6 && uint.TryParse(span, System.Globalization.NumberStyles.HexNumber, null, out var rgb))
            {
                color = FromUInt32(0xFF000000u | rgb);
                return true;
            }
            if (span.Length == 8 && uint.TryParse(span, System.Globalization.NumberStyles.HexNumber, null, out var argb))
            {
                color = FromUInt32(argb);
                return true;
            }
            if (span.Length == 3)
            {
                Span<char> expanded = stackalloc char[6];
                expanded[0] = expanded[1] = span[0];
                expanded[2] = expanded[3] = span[1];
                expanded[4] = expanded[5] = span[2];
                if (uint.TryParse(expanded, System.Globalization.NumberStyles.HexNumber, null, out var r3))
                {
                    color = FromUInt32(0xFF000000u | r3);
                    return true;
                }
            }
            return false;
        }
    }

    public static class Colors
    {
        public static readonly Color Transparent = new(0, 0, 0, 0);
        public static readonly Color Black = new(255, 0, 0, 0);
        public static readonly Color White = new(255, 255, 255, 255);
        public static readonly Color Gray = new(255, 128, 128, 128);
        public static readonly Color LightGray = new(255, 211, 211, 211);
        public static readonly Color Red = new(255, 255, 0, 0);
        public static readonly Color Green = new(255, 0, 128, 0);
        public static readonly Color Blue = new(255, 0, 0, 255);
    }

    public interface IBrush
    {
        double Opacity { get; }
    }

    public interface ISolidColorBrush : IBrush
    {
        Color Color { get; }
    }

    public class SolidColorBrush : ISolidColorBrush
    {
        public Color Color { get; set; }
        public double Opacity { get; set; } = 1.0;

        public SolidColorBrush() { }
        public SolidColorBrush(Color color, double opacity = 1.0)
        {
            Color = color;
            Opacity = opacity;
        }

        public static SolidColorBrush Parse(string s) => new(Color.Parse(s));
        public override string ToString() => Color.ToString();
    }

    public static class Brushes
    {
        public static readonly SolidColorBrush Transparent = new(Colors.Transparent);
        public static readonly SolidColorBrush Black = new(Colors.Black);
        public static readonly SolidColorBrush White = new(Colors.White);
        public static readonly SolidColorBrush Gray = new(Colors.Gray);
        public static readonly SolidColorBrush LightGray = new(Colors.LightGray);
    }

    public interface IImage
    {
        Avalonia.Size Size { get; }
    }

    public class FontFamily
    {
        public static readonly FontFamily Default = new("System");
        public string Name { get; }
        public FontFamily(string name) => Name = name;
        public override string ToString() => Name;
    }

    public enum FontWeight
    {
        Thin = 100, ExtraLight = 200, Light = 300, Normal = 400, Regular = 400,
        Medium = 500, SemiBold = 600, Bold = 700, ExtraBold = 800, Black = 900
    }

    public enum FontStyle { Normal, Italic, Oblique }

    public class Geometry
    {
        public string PathData { get; }
        public Geometry(string pathData = "") => PathData = pathData;
        public static Geometry Parse(string pathData) => new(pathData);
        public override string ToString() => PathData;
    }

    public sealed class StreamGeometry : Geometry
    {
        public StreamGeometry(string pathData = "") : base(pathData) { }
    }

    public readonly record struct BoxShadow(double OffsetX, double OffsetY, double Blur, double Spread, Color Color, bool IsInset = false);
    public sealed class BoxShadows
    {
        public BoxShadow[] Items { get; }
        public BoxShadows(params BoxShadow[] items) => Items = items;
    }
}

namespace Avalonia.Media.Imaging
{
    using Avalonia.Platform;

    public enum BitmapInterpolationMode { Unspecified, None, LowQuality, MediumQuality, HighQuality }

    public class Bitmap : IImage, IDisposable
    {
        private AwAUI.Graphics.Bitmap? _awBitmap;
        private readonly object _lock = new();
        private bool _disposed;

        public AwAUI.Graphics.Bitmap? NativeBitmap => _awBitmap;
        public Avalonia.PixelSize PixelSize { get; }
        public Avalonia.Size Size => new(PixelSize.Width, PixelSize.Height);
        public Avalonia.Vector Dpi { get; } = new(96, 96);

        public Bitmap(AwAUI.Graphics.Bitmap awBitmap)
        {
            _awBitmap = awBitmap ?? throw new ArgumentNullException(nameof(awBitmap));
            PixelSize = new(awBitmap.Width, awBitmap.Height);
        }

        public Bitmap(Stream stream)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            _awBitmap = DecodeBytes(ms.ToArray());
            PixelSize = new(_awBitmap.Width, _awBitmap.Height);
        }

        public Bitmap(string filePath)
        {
            var bytes = File.ReadAllBytes(filePath);
            _awBitmap = DecodeBytes(bytes);
            PixelSize = new(_awBitmap.Width, _awBitmap.Height);
        }

        public Bitmap(PixelFormat format, AlphaFormat alphaFormat, IntPtr data, Avalonia.PixelSize size, Avalonia.Vector dpi, int stride)
        {
            PixelSize = size;
            Dpi = dpi;
            var aw = new AwAUI.Graphics.Bitmap(size.ToAw(), AwAUI.Graphics.PixelFormat.Bgra8888);
            var copyBytes = Math.Min(stride, aw.RowBytes);
            for (var y = 0; y < size.Height; y++)
            {
                var src = IntPtr.Add(data, y * stride);
                var row = aw.GetRow(y);
                unsafe
                {
                    Buffer.MemoryCopy((void*)src, System.Runtime.CompilerServices.Unsafe.AsPointer(ref MemoryMarshal.GetReference(row)), row.Length, copyBytes);
                }
            }
            aw.Invalidate();
            _awBitmap = aw;
        }

        public static Bitmap DecodeToWidth(Stream stream, int width, BitmapInterpolationMode interpolationMode = BitmapInterpolationMode.HighQuality)
        {
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();
            using var skBitmap = SkiaSharp.SKBitmap.Decode(bytes);
            if (skBitmap == null) return new Bitmap(new AwAUI.Graphics.Bitmap(new AwAUI.PixelSize(1, 1), AwAUI.Graphics.PixelFormat.Bgra8888));
            if (skBitmap.Width <= width)
                return FromSkBitmap(skBitmap);
            var height = Math.Max(1, (int)Math.Round(skBitmap.Height * (width / (double)skBitmap.Width)));
            using var resized = skBitmap.Resize(new SkiaSharp.SKImageInfo(width, height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul), SkiaSharp.SKSamplingOptions.Default);
            return FromSkBitmap(resized ?? skBitmap);
        }

        public static Bitmap DecodeToHeight(Stream stream, int height, BitmapInterpolationMode interpolationMode = BitmapInterpolationMode.HighQuality)
        {
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();
            using var skBitmap = SkiaSharp.SKBitmap.Decode(bytes);
            if (skBitmap == null) return new Bitmap(new AwAUI.Graphics.Bitmap(new AwAUI.PixelSize(1, 1), AwAUI.Graphics.PixelFormat.Bgra8888));
            if (skBitmap.Height <= height)
                return FromSkBitmap(skBitmap);
            var width = Math.Max(1, (int)Math.Round(skBitmap.Width * (height / (double)skBitmap.Height)));
            using var resized = skBitmap.Resize(new SkiaSharp.SKImageInfo(width, height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul), SkiaSharp.SKSamplingOptions.Default);
            return FromSkBitmap(resized ?? skBitmap);
        }

        public static Bitmap FromSkBitmap(SkiaSharp.SKBitmap source)
        {
            SkiaSharp.SKBitmap converted = source;
            var ownsConverted = false;
            if (source.ColorType != SkiaSharp.SKColorType.Bgra8888 || source.AlphaType != SkiaSharp.SKAlphaType.Premul)
            {
                converted = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(
                    source.Width, source.Height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul));
                source.CopyTo(converted, SkiaSharp.SKColorType.Bgra8888);
                ownsConverted = true;
            }
            try
            {
                var aw = new AwAUI.Graphics.Bitmap(new AwAUI.PixelSize(converted.Width, converted.Height), AwAUI.Graphics.PixelFormat.Bgra8888);
                var srcPtr = converted.GetPixels();
                var srcStride = converted.RowBytes;
                var copyBytes = Math.Min(srcStride, aw.RowBytes);
                for (var y = 0; y < converted.Height; y++)
                {
                    var row = aw.GetRow(y);
                    unsafe
                    {
                        Buffer.MemoryCopy((void*)IntPtr.Add(srcPtr, y * srcStride),
                            System.Runtime.CompilerServices.Unsafe.AsPointer(ref MemoryMarshal.GetReference(row)),
                            row.Length, copyBytes);
                    }
                }
                aw.Invalidate();
                return new Bitmap(aw);
            }
            finally
            {
                if (ownsConverted) converted.Dispose();
            }
        }

        private static AwAUI.Graphics.Bitmap DecodeBytes(byte[] bytes)
        {
            try
            {
                var aw = AwAUI.Imaging.ImageDecoder.Decode(bytes);
                if (aw != null) return aw;
            }
            catch { }
            using var sk = SkiaSharp.SKBitmap.Decode(bytes);
            if (sk == null)
                return new AwAUI.Graphics.Bitmap(new AwAUI.PixelSize(1, 1), AwAUI.Graphics.PixelFormat.Bgra8888);
            using var wrapped = FromSkBitmap(sk);
            var owned = wrapped._awBitmap!;
            wrapped._awBitmap = null;
            return owned;
        }

        public void CopyPixels(Avalonia.PixelRect sourceRect, IntPtr buffer, int bufferSize, int stride)
        {
            if (_awBitmap == null || buffer == IntPtr.Zero) return;
            var x0 = Math.Clamp(sourceRect.X, 0, _awBitmap.Width);
            var y0 = Math.Clamp(sourceRect.Y, 0, _awBitmap.Height);
            var w = Math.Clamp(sourceRect.Width, 0, _awBitmap.Width - x0);
            var h = Math.Clamp(sourceRect.Height, 0, _awBitmap.Height - y0);
            if (w <= 0 || h <= 0) return;
            var rowCopy = Math.Min(w * 4, stride);
            for (var y = 0; y < h; y++)
            {
                var offset = (y + 1) * stride;
                if (offset > bufferSize) break;
                var row = _awBitmap.GetRow(y0 + y);
                unsafe
                {
                    fixed (byte* srcPtr = &MemoryMarshal.GetReference(row))
                    {
                        Buffer.MemoryCopy(srcPtr + x0 * 4, (void*)IntPtr.Add(buffer, y * stride), rowCopy, Math.Min(rowCopy, Math.Max(0, row.Length - x0 * 4)));
                    }
                }
            }
        }

        public void Save(string fileName, int? quality = null)
        {
            using var fs = File.Create(fileName);
            Save(fs, quality);
        }

        public void Save(Stream stream, int? quality = null)
        {
            var aw = _awBitmap;
            if (aw == null) return;
            var rgba = aw.ToRgbaUnpremultiplied();
            var info = new SkiaSharp.SKImageInfo(aw.Width, aw.Height, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Unpremul);
            using var data = SkiaSharp.SKData.CreateCopy(rgba);
            using var img = SkiaSharp.SKImage.FromPixels(info, data, aw.Width * 4);
            using var encoded = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, quality ?? 90);
            encoded?.SaveTo(stream);
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                _awBitmap?.Dispose();
                _awBitmap = null;
            }
        }
    }

    public sealed class WriteableBitmap : Bitmap
    {
        public WriteableBitmap(Avalonia.PixelSize size, Avalonia.Vector dpi, PixelFormat format, AlphaFormat alphaFormat)
            : base(new AwAUI.Graphics.Bitmap(size.ToAw(), AwAUI.Graphics.PixelFormat.Bgra8888)) { }
    }
}

namespace Avalonia.Platform
{
    public enum PixelFormat { Rgb565, Rgba8888, Bgra8888, Gray8 }
    public enum AlphaFormat { Premul, Unpremul, Opaque }

    public interface IPlatformHandle
    {
        IntPtr Handle { get; }
        string? HandleDescriptor { get; }
    }

    public sealed class PlatformHandle(IntPtr handle, string? descriptor) : IPlatformHandle
    {
        public IntPtr Handle { get; } = handle;
        public string? HandleDescriptor { get; } = descriptor;
    }

    public static class AssetLoader
    {
        public static bool Exists(Uri uri)
        {
            if (TryResolvePath(uri) != null) return true;
            var asm = typeof(AssetLoader).Assembly;
            var name = uri.AbsolutePath.TrimStart('/').Replace('/', '.');
            foreach (var res in asm.GetManifestResourceNames())
            {
                if (res.EndsWith(name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public static Stream Open(Uri uri)
        {
            var path = TryResolvePath(uri);
            if (path != null && File.Exists(path))
                return File.OpenRead(path);
            var asm = typeof(AssetLoader).Assembly;
            var name = uri.AbsolutePath.TrimStart('/').Replace('/', '.');
            foreach (var res in asm.GetManifestResourceNames())
            {
                if (res.EndsWith(name, StringComparison.OrdinalIgnoreCase))
                    return asm.GetManifestResourceStream(res)!;
            }
            throw new FileNotFoundException($"Asset not found: {uri}");
        }

        private static string? TryResolvePath(Uri uri)
        {
            var rel = uri.AbsolutePath.TrimStart('/');
            var candidate = Path.Combine(AppContext.BaseDirectory, rel);
            if (File.Exists(candidate)) return candidate;
            var devCandidate = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", rel));
            return File.Exists(devCandidate) ? devCandidate : null;
        }
    }
}

namespace Avalonia.Input
{
    [Flags]
    public enum KeyModifiers
    {
        None = 0,
        Alt = 1,
        Control = 2,
        Shift = 4,
        Meta = 8
    }

    public enum Key
    {
        None = 0, Back = 2, Tab = 3, Enter = 6, Return = 6, Escape = 13, Space = 18,
        PageUp = 19, PageDown = 20, End = 21, Home = 22, Left = 23, Up = 24, Right = 25, Down = 26,
        Insert = 31, Delete = 32,
        D0 = 34, D1 = 35, D2 = 36, D3 = 37, D4 = 38, D5 = 39, D6 = 40, D7 = 41, D8 = 42, D9 = 43,
        A = 44, B = 45, C = 46, D = 47, E = 48, F = 49, G = 50, H = 51, I = 52, J = 53,
        K = 54, L = 55, M = 56, N = 57, O = 58, P = 59, Q = 60, R = 61, S = 62, T = 63,
        U = 64, V = 65, W = 66, X = 67, Y = 68, Z = 69,
        LWin = 70, RWin = 71,
        F1 = 90, F2 = 91, F3 = 92, F4 = 93, F5 = 94, F6 = 95,
        F7 = 96, F8 = 97, F9 = 98, F10 = 99, F11 = 100, F12 = 101,
        F13 = 102, F14 = 103, F15 = 104, F16 = 105, F17 = 106, F18 = 107,
        F19 = 108, F20 = 109, F21 = 110, F22 = 111, F23 = 112, F24 = 113,
        LeftShift = 116, RightShift = 117, LeftCtrl = 118, RightCtrl = 119,
        LeftAlt = 120, RightAlt = 121,
        OemSemicolon = 140, OemPlus = 141, OemComma = 142, OemMinus = 143,
        OemPeriod = 144, OemQuestion = 145, OemTilde = 146, OemOpenBrackets = 149,
        OemBackslash = 154, OemPipe = 150, OemCloseBrackets = 151, OemQuotes = 152,
        Oem1 = 140, Oem2 = 145, Oem3 = 146, Oem4 = 149, Oem5 = 150, Oem6 = 151, Oem7 = 152
    }

    public sealed class KeyGesture(Key key, KeyModifiers modifiers = KeyModifiers.None)
    {
        public Key Key { get; } = key;
        public KeyModifiers KeyModifiers { get; } = modifiers;
        public override string ToString() => KeyModifiers == KeyModifiers.None ? Key.ToString() : $"{KeyModifiers}+{Key}";
    }

    public class KeyEventArgs : EventArgs
    {
        public Key Key { get; set; }
        public KeyModifiers KeyModifiers { get; set; }
        public bool Handled { get; set; }
    }

    public interface IInputElement { }
}

namespace Avalonia.Input.Platform
{
    public interface IClipboard
    {
        Task<string?> GetTextAsync();
        Task<string?> TryGetTextAsync() => GetTextAsync();
        Task SetTextAsync(string? text);
        Task ClearAsync();
    }
}
