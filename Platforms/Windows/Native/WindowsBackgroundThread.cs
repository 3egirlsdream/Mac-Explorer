using System.Runtime.InteropServices;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// Enables Windows kernel background thread mode (very low CPU, I/O, and memory page priority)
/// for low-cost background folder size calculation.
/// </summary>
internal static class WindowsBackgroundThread
{
    private const int THREAD_MODE_BACKGROUND_BEGIN = 0x00010000;
    private const int THREAD_MODE_BACKGROUND_END = 0x00020000;

    public static bool TryEnterBackgroundMode()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        return SetThreadPriority(GetCurrentThread(), THREAD_MODE_BACKGROUND_BEGIN);
    }

    public static void LeaveBackgroundMode()
    {
        if (!OperatingSystem.IsWindows())
            return;
        SetThreadPriority(GetCurrentThread(), THREAD_MODE_BACKGROUND_END);
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadPriority(IntPtr hThread, int nPriority);
}
