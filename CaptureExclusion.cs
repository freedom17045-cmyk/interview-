using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DevAssist.Native;

/// <summary>Applies Windows capture exclusion to each DevAssist WPF window.</summary>
public static class CaptureExclusion
{
    private const uint WDA_NONE = 0x00;
    private const uint WDA_MONITOR = 0x01;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);

    /// <summary>Registers a window for exclusion as soon as its native handle exists.</summary>
    public static void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        void Apply(object? sender, EventArgs e)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
                Exclude(hwnd);
        }

        window.SourceInitialized += Apply;

        // Also support windows that already created their HWND before Attach was called.
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
            Apply(window, EventArgs.Empty);
    }

    /// <summary>Returns true if Windows accepted either exclusion mode.</summary>
    public static bool Exclude(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;

        // Windows 10 version 2004+ hides the window from supported capture APIs.
        if (SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE))
            return true;

        // Older Windows versions may only support making the window appear black.
        return SetWindowDisplayAffinity(hwnd, WDA_MONITOR);
    }

    public static bool Restore(IntPtr hwnd)
    {
        return hwnd != IntPtr.Zero && SetWindowDisplayAffinity(hwnd, WDA_NONE);
    }
}
