using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Drawing = System.Drawing;

namespace Nook
{
    /// <summary>单块显示器的物理像素边界、工作区和独立 DPI 缩放。</summary>
    public readonly record struct MonitorMetrics(
        IntPtr Handle,
        Rect BoundsPx,
        Rect WorkPx,
        double ScaleX,
        double ScaleY)
    {
        public Rect WorkDip => new(
            WorkPx.Left / ScaleX,
            WorkPx.Top / ScaleY,
            WorkPx.Width / ScaleX,
            WorkPx.Height / ScaleY);

        public Rect BoundsDip => new(
            BoundsPx.Left / ScaleX,
            BoundsPx.Top / ScaleY,
            BoundsPx.Width / ScaleX,
            BoundsPx.Height / ScaleY);
    }

    /// <summary>多显示器 + 混合 DPI 辅助：所有跨屏命中检测与抓屏坐标均以物理像素为准。</summary>
    internal static class MonitorHelper
    {
        private const uint MONITOR_DEFAULTTOPRIMARY = 1;
        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const int MDT_EFFECTIVE_DPI = 0;

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        public static MonitorMetrics Primary() =>
            FromHandle(MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY));

        public static MonitorMetrics FromPoint(Drawing.Point pt) =>
            FromHandle(MonitorFromPoint(new POINT { X = pt.X, Y = pt.Y }, MONITOR_DEFAULTTONEAREST));

        public static MonitorMetrics FromWindow(Window window)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return Primary();
            return FromHandle(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST));
        }

        public static MonitorMetrics FromHandle(IntPtr hMon)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (hMon != IntPtr.Zero && GetMonitorInfo(hMon, ref mi))
            {
                double sx = 1.0, sy = 1.0;
                try
                {
                    if (GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY) == 0 && dpiX > 0 && dpiY > 0)
                    {
                        sx = dpiX / 96.0;
                        sy = dpiY / 96.0;
                    }
                }
                catch { }

                var bounds = new Rect(mi.rcMonitor.Left, mi.rcMonitor.Top,
                    mi.rcMonitor.Right - mi.rcMonitor.Left, mi.rcMonitor.Bottom - mi.rcMonitor.Top);
                var work = new Rect(mi.rcWork.Left, mi.rcWork.Top,
                    mi.rcWork.Right - mi.rcWork.Left, mi.rcWork.Bottom - mi.rcWork.Top);

                return new MonitorMetrics(hMon, bounds, work, sx, sy);
            }

            var fallback = SystemParameters.WorkArea;
            return new MonitorMetrics(IntPtr.Zero, fallback, fallback, 1.0, 1.0);
        }

        public static bool TryGetWindowRectPx(Window window, out int x, out int y, out int w, out int h)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out RECT r))
            {
                x = r.Left;
                y = r.Top;
                w = r.Right - r.Left;
                h = r.Bottom - r.Top;
                return w > 0 && h > 0;
            }

            x = y = w = h = 0;
            return false;
        }

        public static bool ContainsScreenPoint(Window window, Drawing.Point pt)
        {
            if (!window.IsVisible) return false;
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out RECT r)) return false;

            return pt.X >= r.Left && pt.X <= r.Right && pt.Y >= r.Top && pt.Y <= r.Bottom;
        }

        /// <summary>先用物理坐标把窗口挪到目标屏，触发 PerMonitorV2 DPI 切换后再做 DIP 布局。</summary>
        public static void MoveWindowToPx(Window window, int x, int y)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    }
}
