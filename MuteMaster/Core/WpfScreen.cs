using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace MuteMaster.Core
{
    /// <summary>
    /// Monitor geometry in raw device pixels. Everything here deliberately
    /// stays in physical pixels: WPF's Left/Top are ambiguous across monitors
    /// with different scaling, so the overlay is placed with SetWindowPos.
    /// </summary>
    public sealed class ScreenInfo
    {
        public IntPtr Handle { get; init; }
        public int WorkLeft { get; init; }
        public int WorkTop { get; init; }
        public int WorkRight { get; init; }
        public int WorkBottom { get; init; }

        // Full monitor rectangle, taskbar included — what a screen-edge border
        // needs to frame, as opposed to the work area a window is placed in.
        public int MonitorLeft { get; init; }
        public int MonitorTop { get; init; }
        public int MonitorRight { get; init; }
        public int MonitorBottom { get; init; }

        /// <summary>Monitor scale factor, e.g. 1.5 for 150%.</summary>
        public double DpiScale { get; init; } = 1.0;

        public int MonitorWidth  => MonitorRight - MonitorLeft;
        public int MonitorHeight => MonitorBottom - MonitorTop;
    }

    public static class WpfScreen
    {
        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromRect(ref RECT lprc, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT p);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        private const uint MONITOR_DEFAULTTONULL    = 0;
        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const int MDT_EFFECTIVE_DPI = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        public static bool TryGetCursorPos(out int x, out int y)
        {
            x = 0; y = 0;
            try
            {
                if (!GetCursorPos(out POINT p)) return false;
                x = p.X; y = p.Y;
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// True when the rectangle (device pixels) overlaps at least one
        /// monitor. Used to catch positions stranded off-screen by a
        /// resolution change, an undock, or Win+P. Fails open: if the check
        /// itself errors, the caller should leave the window where it is.
        /// </summary>
        public static bool IsRectOnAnyMonitor(int left, int top, int width, int height)
        {
            try
            {
                var r = new RECT { Left = left, Top = top, Right = left + width, Bottom = top + height };
                return MonitorFromRect(ref r, MONITOR_DEFAULTTONULL) != IntPtr.Zero;
            }
            catch { return true; }
        }

        /// <summary>Every attached monitor, for chrome that spans the desktop.</summary>
        public static List<ScreenInfo> GetAllScreens()
        {
            var found = new List<ScreenInfo>();
            try
            {
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMonitor, IntPtr hdc, ref RECT r, IntPtr d) =>
                {
                    var info = BuildScreenInfo(hMonitor);
                    if (info != null) found.Add(info);
                    return true;
                }, IntPtr.Zero);
            }
            catch { }

            if (found.Count == 0)
            {
                var primary = GetPrimaryScreen();
                if (primary != null) found.Add(primary);
            }
            return found;
        }

        /// <summary>Monitor under the mouse cursor, or null if it cannot be read.</summary>
        public static ScreenInfo? GetScreenFromCursor()
        {
            if (!TryGetCursorPos(out int x, out int y)) return null;
            try { return BuildScreenInfo(MonitorFromPoint(new POINT { X = x, Y = y }, MONITOR_DEFAULTTONEAREST)); }
            catch { return null; }
        }

        public static ScreenInfo? GetScreenFromWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return null;
            try { return BuildScreenInfo(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST)); }
            catch { return null; }
        }

        public static ScreenInfo? GetPrimaryScreen()
        {
            try { return BuildScreenInfo(MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTONEAREST)); }
            catch { return null; }
        }

        private static ScreenInfo? BuildScreenInfo(IntPtr hMonitor)
        {
            if (hMonitor == IntPtr.Zero) return null;

            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(hMonitor, ref mi)) return null;

            double scale = 1.0;
            try
            {
                if (GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
                    scale = dpiX / 96.0;
            }
            catch { }

            return new ScreenInfo
            {
                Handle        = hMonitor,
                WorkLeft      = mi.rcWork.Left,
                WorkTop       = mi.rcWork.Top,
                WorkRight     = mi.rcWork.Right,
                WorkBottom    = mi.rcWork.Bottom,
                MonitorLeft   = mi.rcMonitor.Left,
                MonitorTop    = mi.rcMonitor.Top,
                MonitorRight  = mi.rcMonitor.Right,
                MonitorBottom = mi.rcMonitor.Bottom,
                DpiScale      = scale
            };
        }
    }
}
