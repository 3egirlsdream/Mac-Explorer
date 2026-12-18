using System;
using System.Runtime.InteropServices;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// Win32 DPAPI (CryptProtectData / CryptUnprotectData) wrapper scoped to the current Windows user
/// with CRYPTPROTECT_UI_FORBIDDEN so archive/credential keys stay encrypted at rest with zero prompts.
/// </summary>
internal static class WindowsDpapiNative
{
    private const uint CRYPTPROTECT_UI_FORBIDDEN = 0x01;

    public static byte[] Protect(byte[] plaintext, byte[]? entropy = null)
    {
        if (plaintext == null || plaintext.Length == 0)
            throw new ArgumentException("Plaintext cannot be empty.", nameof(plaintext));

        var inBlob = default(DATA_BLOB);
        var entropyBlob = default(DATA_BLOB);
        var outBlob = default(DATA_BLOB);
        GCHandle inHandle = default;
        GCHandle entropyHandle = default;

        try
        {
            inHandle = GCHandle.Alloc(plaintext, GCHandleType.Pinned);
            inBlob = new DATA_BLOB { cbData = (uint)plaintext.Length, pbData = inHandle.AddrOfPinnedObject() };

            IntPtr entropyPtr = IntPtr.Zero;
            if (entropy is { Length: > 0 })
            {
                entropyHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
                entropyBlob = new DATA_BLOB { cbData = (uint)entropy.Length, pbData = entropyHandle.AddrOfPinnedObject() };
                entropyPtr = Marshal.AllocHGlobal(Marshal.SizeOf<DATA_BLOB>());
                Marshal.StructureToPtr(entropyBlob, entropyPtr, false);
            }

            try
            {
                if (!CryptProtectData(ref inBlob, null, entropyPtr, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, result.Length);
                return result;
            }
            finally
            {
                if (entropyPtr != IntPtr.Zero) Marshal.FreeHGlobal(entropyPtr);
            }
        }
        finally
        {
            if (inHandle.IsAllocated) inHandle.Free();
            if (entropyHandle.IsAllocated) entropyHandle.Free();
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    public static byte[]? TryUnprotect(byte[] ciphertext, byte[]? entropy = null)
    {
        if (ciphertext == null || ciphertext.Length == 0)
            return null;

        var inBlob = default(DATA_BLOB);
        var entropyBlob = default(DATA_BLOB);
        var outBlob = default(DATA_BLOB);
        GCHandle inHandle = default;
        GCHandle entropyHandle = default;

        try
        {
            inHandle = GCHandle.Alloc(ciphertext, GCHandleType.Pinned);
            inBlob = new DATA_BLOB { cbData = (uint)ciphertext.Length, pbData = inHandle.AddrOfPinnedObject() };

            IntPtr entropyPtr = IntPtr.Zero;
            if (entropy is { Length: > 0 })
            {
                entropyHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
                entropyBlob = new DATA_BLOB { cbData = (uint)entropy.Length, pbData = entropyHandle.AddrOfPinnedObject() };
                entropyPtr = Marshal.AllocHGlobal(Marshal.SizeOf<DATA_BLOB>());
                Marshal.StructureToPtr(entropyBlob, entropyPtr, false);
            }

            try
            {
                if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, entropyPtr, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
                    return null;

                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, result.Length);
                return result;
            }
            finally
            {
                if (entropyPtr != IntPtr.Zero) Marshal.FreeHGlobal(entropyPtr);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (inHandle.IsAllocated) inHandle.Free();
            if (entropyHandle.IsAllocated) entropyHandle.Free();
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public uint cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
