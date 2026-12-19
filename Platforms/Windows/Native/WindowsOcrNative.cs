using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using SkiaSharp;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// Direct WinRT COM ABI interop for Windows.Media.Ocr without referencing Microsoft.Windows.SDK.NET.dll (~23.7 MB).
/// NativeAOT-compatible and reflection-free.
/// </summary>
internal static unsafe class WindowsOcrNative
{
    private static readonly Guid IID_IOcrEngineStatics = new("5bffa85a-3384-3540-9940-699120d428a8");
    private static readonly Guid IID_ISoftwareBitmapStatics = new("df0385db-672f-4a9d-806e-c2442f343e86");
    private static readonly Guid IID_IBufferFactory = new("71af914d-c10f-484b-bc50-14bc623b3a27");
    private static readonly Guid IID_IBufferByteAccess = new("905a0fef-bc53-11df-8c49-001e4fc686da");
    private static readonly Guid IID_IAsyncInfo = new("00000036-0000-0000-c000-000000000046");
    private static readonly Guid IID_IClosable = new("30d5a829-7fa4-4026-83bb-d75bae4ea99e");

    private const int BitmapPixelFormatBgra8 = 87;
    private const int BitmapAlphaModePremultiplied = 0;
    private const int AsyncStatusStarted = 0;
    private const int AsyncStatusCompleted = 1;

    public static bool HasAvailableLanguages()
    {
        EnsureRoInitialized();
        var statics = GetActivationFactory("Windows.Media.Ocr.OcrEngine", IID_IOcrEngineStatics);
        if (statics == IntPtr.Zero) return false;
        try
        {
            IntPtr vec = IntPtr.Zero;
            var hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)VTable(statics)[7])(statics, &vec);
            if (hr < 0 || vec == IntPtr.Zero) return false;
            try
            {
                uint size = 0;
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)VTable(vec)[7])(vec, &size);
                return hr >= 0 && size > 0;
            }
            finally { Release(vec); }
        }
        finally { Release(statics); }
    }

    public static List<(string LineText, List<string> Words)> RecognizeFile(string filePath, CancellationToken ct)
    {
        var output = new List<(string, List<string>)>();
        EnsureRoInitialized();

        var ocrStatics = GetActivationFactory("Windows.Media.Ocr.OcrEngine", IID_IOcrEngineStatics);
        if (ocrStatics == IntPtr.Zero) return output;

        IntPtr engine = IntPtr.Zero;
        try
        {
            uint maxDim = 2600;
            ((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)VTable(ocrStatics)[6])(ocrStatics, &maxDim);
            if (maxDim == 0) maxDim = 2600;

            var hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)VTable(ocrStatics)[10])(ocrStatics, &engine);
            if (hr < 0 || engine == IntPtr.Zero)
            {
                IntPtr langs = IntPtr.Zero;
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)VTable(ocrStatics)[7])(ocrStatics, &langs);
                if (hr >= 0 && langs != IntPtr.Zero)
                {
                    try
                    {
                        uint count = 0;
                        if (((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)VTable(langs)[7])(langs, &count) >= 0 && count > 0)
                        {
                            IntPtr firstLang = IntPtr.Zero;
                            if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)VTable(langs)[6])(langs, 0, &firstLang) >= 0 && firstLang != IntPtr.Zero)
                            {
                                try
                                {
                                    ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)VTable(ocrStatics)[9])(ocrStatics, firstLang, &engine);
                                }
                                finally { Release(firstLang); }
                            }
                        }
                    }
                    finally { Release(langs); }
                }
            }
            if (engine == IntPtr.Zero) return output;

            ct.ThrowIfCancellationRequested();
            using var decoded = DecodeToBgra8Premul(filePath, (int)maxDim);
            if (decoded == null || decoded.Width <= 0 || decoded.Height <= 0) return output;

            ct.ThrowIfCancellationRequested();
            var softwareBitmap = CreateSoftwareBitmap(decoded);
            if (softwareBitmap == IntPtr.Zero) return output;
            try
            {
                IntPtr asyncOp = IntPtr.Zero;
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)VTable(engine)[6])(engine, softwareBitmap, &asyncOp);
                if (hr < 0 || asyncOp == IntPtr.Zero) return output;
                try
                {
                    if (!WaitAsyncOperation(asyncOp, ct)) return output;
                    IntPtr ocrResult = IntPtr.Zero;
                    hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)VTable(asyncOp)[8])(asyncOp, &ocrResult);
                    if (hr < 0 || ocrResult == IntPtr.Zero) return output;
                    try
                    {
                        CollectOcrResult(ocrResult, output);
                    }
                    finally { Release(ocrResult); }
                }
                finally { Release(asyncOp); }
            }
            finally
            {
                CloseAndRelease(softwareBitmap);
            }
        }
        finally
        {
            Release(engine);
            Release(ocrStatics);
        }

        return output;
    }

    private static SKBitmap? DecodeToBgra8Premul(string filePath, int maxDim)
    {
        using var codec = SKCodec.Create(filePath);
        if (codec == null) return null;
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0) return null;

        var targetW = info.Width;
        var targetH = info.Height;
        if (targetW > maxDim || targetH > maxDim)
        {
            var scale = Math.Min((double)maxDim / targetW, (double)maxDim / targetH);
            targetW = Math.Max(1, (int)Math.Floor(targetW * scale));
            targetH = Math.Max(1, (int)Math.Floor(targetH * scale));
        }

        var decodeInfo = new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var full = new SKBitmap(decodeInfo);
        var result = codec.GetPixels(decodeInfo, full.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            full.Dispose();
            return null;
        }

        if (targetW == info.Width && targetH == info.Height)
            return full;

        var scaledInfo = new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul);
        var scaled = full.Resize(scaledInfo, new SKSamplingOptions(SKFilterMode.Linear));
        full.Dispose();
        return scaled;
    }

    private static IntPtr CreateSoftwareBitmap(SKBitmap bitmap)
    {
        var byteCount = (uint)bitmap.ByteCount;
        var bufferFactory = GetActivationFactory("Windows.Storage.Streams.Buffer", IID_IBufferFactory);
        if (bufferFactory == IntPtr.Zero) return IntPtr.Zero;

        IntPtr buffer = IntPtr.Zero;
        try
        {
            var hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)VTable(bufferFactory)[6])(bufferFactory, byteCount, &buffer);
            if (hr < 0 || buffer == IntPtr.Zero) return IntPtr.Zero;

            hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)VTable(buffer)[8])(buffer, byteCount);
            if (hr < 0) return IntPtr.Zero;

            var byteAccess = QueryInterface(buffer, IID_IBufferByteAccess);
            if (byteAccess == IntPtr.Zero) return IntPtr.Zero;
            try
            {
                byte* dst = null;
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, byte**, int>)VTable(byteAccess)[3])(byteAccess, &dst);
                if (hr < 0 || dst == null) return IntPtr.Zero;
                Buffer.MemoryCopy((void*)bitmap.GetPixels(), dst, byteCount, byteCount);
            }
            finally { Release(byteAccess); }

            var sbStatics = GetActivationFactory("Windows.Graphics.Imaging.SoftwareBitmap", IID_ISoftwareBitmapStatics);
            if (sbStatics == IntPtr.Zero) return IntPtr.Zero;
            try
            {
                IntPtr sb = IntPtr.Zero;
                // Slot 10: CreateCopyWithAlphaFromBuffer(IBuffer, BitmapPixelFormat, int width, int height, BitmapAlphaMode, out ISoftwareBitmap)
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int, int, int, IntPtr*, int>)VTable(sbStatics)[10])(
                    sbStatics, buffer, BitmapPixelFormatBgra8, bitmap.Width, bitmap.Height, BitmapAlphaModePremultiplied, &sb);
                return hr >= 0 ? sb : IntPtr.Zero;
            }
            finally { Release(sbStatics); }
        }
        finally
        {
            Release(buffer);
            Release(bufferFactory);
        }
    }

    private static bool WaitAsyncOperation(IntPtr asyncOp, CancellationToken ct)
    {
        var info = QueryInterface(asyncOp, IID_IAsyncInfo);
        if (info == IntPtr.Zero) return false;
        try
        {
            var spin = new SpinWait();
            while (true)
            {
                if (ct.IsCancellationRequested)
                {
                    ((delegate* unmanaged[Stdcall]<IntPtr, int>)VTable(info)[9])(info);
                    ct.ThrowIfCancellationRequested();
                }

                int status = 0;
                var hr = ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)VTable(info)[7])(info, &status);
                if (hr < 0) return false;
                if (status == AsyncStatusCompleted) return true;
                if (status != AsyncStatusStarted) return false;

                if (spin.Count < 10) spin.SpinOnce();
                else Thread.Sleep(5);
            }
        }
        finally { Release(info); }
    }

    private static void CollectOcrResult(IntPtr ocrResult, List<(string LineText, List<string> Words)> output)
    {
        IntPtr linesVec = IntPtr.Zero;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)VTable(ocrResult)[6])(ocrResult, &linesVec);
        if (hr < 0 || linesVec == IntPtr.Zero) return;
        try
        {
            uint lineCount = 0;
            if (((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)VTable(linesVec)[7])(linesVec, &lineCount) < 0) return;
            for (uint i = 0; i < lineCount; i++)
            {
                IntPtr line = IntPtr.Zero;
                if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)VTable(linesVec)[6])(linesVec, i, &line) < 0 || line == IntPtr.Zero)
                    continue;
                try
                {
                    var lineText = ReadHString((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)VTable(line)[7], line)?.Trim();
                    if (string.IsNullOrWhiteSpace(lineText)) continue;

                    var words = new List<string>();
                    IntPtr wordsVec = IntPtr.Zero;
                    if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)VTable(line)[6])(line, &wordsVec) >= 0 && wordsVec != IntPtr.Zero)
                    {
                        try
                        {
                            uint wordCount = 0;
                            if (((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)VTable(wordsVec)[7])(wordsVec, &wordCount) >= 0)
                            {
                                for (uint w = 0; w < wordCount; w++)
                                {
                                    IntPtr word = IntPtr.Zero;
                                    if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)VTable(wordsVec)[6])(wordsVec, w, &word) < 0 || word == IntPtr.Zero)
                                        continue;
                                    try
                                    {
                                        var wordText = ReadHString((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)VTable(word)[7], word)?.Trim();
                                        if (!string.IsNullOrWhiteSpace(wordText))
                                            words.Add(wordText);
                                    }
                                    finally { Release(word); }
                                }
                            }
                        }
                        finally { Release(wordsVec); }
                    }

                    output.Add((lineText, words));
                }
                finally { Release(line); }
            }
        }
        finally { Release(linesVec); }
    }

    private static string? ReadHString(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int> getter, IntPtr obj)
    {
        IntPtr hstr = IntPtr.Zero;
        if (getter(obj, &hstr) < 0 || hstr == IntPtr.Zero) return null;
        try
        {
            var ptr = WindowsGetStringRawBuffer(hstr, out var len);
            return ptr == null || len == 0 ? string.Empty : new string(ptr, 0, (int)len);
        }
        finally { WindowsDeleteString(hstr); }
    }

    private static IntPtr GetActivationFactory(string className, Guid iid)
    {
        if (WindowsCreateString(className, (uint)className.Length, out var hClass) < 0)
            return IntPtr.Zero;
        try
        {
            return RoGetActivationFactory(hClass, ref iid, out var factory) >= 0 ? factory : IntPtr.Zero;
        }
        finally { WindowsDeleteString(hClass); }
    }

    private static void EnsureRoInitialized()
    {
        _ = RoInitialize(1);
    }

    private static IntPtr* VTable(IntPtr obj) => *(IntPtr**)obj;

    private static IntPtr QueryInterface(IntPtr obj, Guid iid)
    {
        if (obj == IntPtr.Zero) return IntPtr.Zero;
        IntPtr result = IntPtr.Zero;
        return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)VTable(obj)[0])(obj, &iid, &result) >= 0
            ? result
            : IntPtr.Zero;
    }

    private static void Release(IntPtr obj)
    {
        if (obj != IntPtr.Zero)
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>)VTable(obj)[2])(obj);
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

    [DllImport("combase.dll")]
    private static extern int RoInitialize(int initType);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern char* WindowsGetStringRawBuffer(IntPtr hstring, out uint length);
}
