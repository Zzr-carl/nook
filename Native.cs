using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Drawing = System.Drawing;

namespace Nook;

/// <summary>单块显示器的物理像素边界、工作区与独立 DPI。</summary>
public readonly record struct MonitorMetrics(
    IntPtr Handle, Rect BoundsPx, Rect WorkPx, double ScaleX, double ScaleY)
{
    public Rect WorkDip => new(WorkPx.Left / ScaleX, WorkPx.Top / ScaleY, WorkPx.Width / ScaleX, WorkPx.Height / ScaleY);
}

internal enum Occlusion { None, Maximized, Fullscreen }

/// <summary>统一 Win32 / COM / 多屏 DPI / 窗口样式辅助，消除跨文件重复 P/Invoke。</summary>
internal static class Native
{
    public const int SIIGBF_BIGGERSIZEOK = 0x01;
    public const uint SIGDN_NORMALDISPLAY = 0x00000000;
    public const uint SIGDN_DESKTOPABSOLUTEPARSING = 0x80028000;
    public const uint SHGFI_ICON = 0x100, SHGFI_LARGEICON = 0x0;
    public const uint MONITOR_DEFAULTTOPRIMARY = 1, MONITOR_DEFAULTTONEAREST = 2;
    public const uint SWP_NOSIZE = 0x01, SWP_NOMOVE = 0x02, SWP_NOZORDER = 0x04, SWP_NOACTIVATE = 0x10;
    public const int GWL_STYLE = -16, GWL_EXSTYLE = -20, WS_MAXIMIZE = 0x01000000, WS_CAPTION = 0x00C00000, WS_EX_TOOLWINDOW = 0x80;
    public static readonly IntPtr HWND_TOPMOST = new(-1);

    [StructLayout(LayoutKind.Sequential)] public struct NativeSize { public int cx, cy; public NativeSize(int x, int y) { cx = x; cy = y; } }
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SHFILEINFO
    {
        public IntPtr hIcon; public int iIcon; public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItemImageFactory { [PreserveSig] int GetImage(NativeSize size, int flags, out IntPtr phbm); }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItem
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(uint sigdnName, out IntPtr ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    public static extern void SHCreateItemFromParsingName([MarshalAs(UnmanagedType.LPWStr)] string path, IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SHGetFileInfo(string path, uint attrs, ref SHFILEINFO psfi, uint cb, uint flags);
    [DllImport("shell32.dll")] public static extern IntPtr ILCombine(IntPtr p1, IntPtr p2);
    [DllImport("shell32.dll")] public static extern void ILFree(IntPtr pidl);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern int SHGetNameFromIDList(IntPtr pidl, uint sigdn, out IntPtr name);
    [DllImport("shell32.dll")] public static extern int SHQueryUserNotificationState(out int state);
    [DllImport("ole32.dll")] public static extern void CoTaskMemFree(IntPtr pv);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr hObj);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT val, int size);
    [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr hMon, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr hWnd, int index, int value);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hWnd, StringBuilder name, int count);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    public static bool HideFromCapture(IntPtr hwnd) { try { return SetWindowDisplayAffinity(hwnd, 0x11); } catch { return false; } }

    public static void SetTopmost(Window w)
    {
        var h = new WindowInteropHelper(w).Handle;
        if (h != IntPtr.Zero) SetWindowPos(h, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public static void HideFromAltTab(Window w)
    {
        var h = new WindowInteropHelper(w).Handle;
        if (h != IntPtr.Zero) SetWindowLong(h, GWL_EXSTYLE, GetWindowLong(h, GWL_EXSTYLE) | WS_EX_TOOLWINDOW);
    }

    public static void SaveVisualPng(Visual visual, double width, double height, string path)
    {
        var dpi = VisualTreeHelper.GetDpi(visual);
        var bmp = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(width * dpi.DpiScaleX)),
            Math.Max(1, (int)Math.Ceiling(height * dpi.DpiScaleY)),
            96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = System.IO.File.Create(path);
        enc.Save(fs);
    }
}

internal static class MonitorHelper
{
    public static MonitorMetrics Primary() => FromHandle(Native.MonitorFromPoint(new Native.POINT(), Native.MONITOR_DEFAULTTOPRIMARY));
    public static MonitorMetrics FromPoint(Drawing.Point pt) => FromHandle(Native.MonitorFromPoint(new Native.POINT { X = pt.X, Y = pt.Y }, Native.MONITOR_DEFAULTTONEAREST));

    public static MonitorMetrics FromWindow(Window w)
    {
        var h = new WindowInteropHelper(w).Handle;
        return h == IntPtr.Zero ? Primary() : FromHandle(Native.MonitorFromWindow(h, Native.MONITOR_DEFAULTTONEAREST));
    }

    public static MonitorMetrics FromHandle(IntPtr hMon)
    {
        var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        if (hMon != IntPtr.Zero && Native.GetMonitorInfo(hMon, ref mi))
        {
            double sx = 1.0, sy = 1.0;
            try { if (Native.GetDpiForMonitor(hMon, 0, out uint dx, out uint dy) == 0 && dx > 0 && dy > 0) { sx = dx / 96.0; sy = dy / 96.0; } } catch { }
            var b = new Rect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right - mi.rcMonitor.Left, mi.rcMonitor.Bottom - mi.rcMonitor.Top);
            var wk = new Rect(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right - mi.rcWork.Left, mi.rcWork.Bottom - mi.rcWork.Top);
            return new MonitorMetrics(hMon, b, wk, sx, sy);
        }
        var fb = SystemParameters.WorkArea;
        return new MonitorMetrics(IntPtr.Zero, fb, fb, 1.0, 1.0);
    }

    public static bool TryGetWindowRectPx(Window win, out int x, out int y, out int w, out int h)
    {
        var hwnd = new WindowInteropHelper(win).Handle;
        if (hwnd != IntPtr.Zero && Native.GetWindowRect(hwnd, out var r))
        {
            x = r.Left; y = r.Top; w = r.Right - r.Left; h = r.Bottom - r.Top;
            return w > 0 && h > 0;
        }
        x = y = w = h = 0;
        return false;
    }

    public static bool ContainsScreenPoint(Window w, Drawing.Point pt) =>
        w.IsVisible && TryGetWindowRectPx(w, out int x, out int y, out int cw, out int ch)
        && pt.X >= x && pt.X <= x + cw && pt.Y >= y && pt.Y <= y + ch;

    /// <summary>物理像素精确定位 WPF 窗口：先移动 HWND 触发 WM_DPICHANGED，再按实际 DPI 回写 Left/Top。</summary>
    public static void PlaceWindowPx(Window win, int leftPx, int topPx, double widthDip, double heightDip, MonitorMetrics mon)
    {
        win.BeginAnimation(Window.LeftProperty, null);
        win.BeginAnimation(Window.TopProperty, null);
        bool auto = win.SizeToContent != SizeToContent.Manual;
        var hwnd = new WindowInteropHelper(win).Handle;
        if (hwnd == IntPtr.Zero)
        {
            if (!auto) { win.Width = widthDip; win.Height = heightDip; }
            win.Left = leftPx / mon.ScaleX;
            win.Top = topPx / mon.ScaleY;
            return;
        }

        if (auto)
            Native.SetWindowPos(hwnd, IntPtr.Zero, leftPx, topPx, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        else
            Native.SetWindowPos(hwnd, IntPtr.Zero, leftPx, topPx,
                Math.Max(1, (int)Math.Round(widthDip * mon.ScaleX)),
                Math.Max(1, (int)Math.Round(heightDip * mon.ScaleY)), Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);

        var dpi = VisualTreeHelper.GetDpi(win);
        double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : mon.ScaleX;
        double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : mon.ScaleY;
        if (!auto) { win.Width = widthDip; win.Height = heightDip; }
        win.Left = leftPx / sx;
        win.Top = topPx / sy;

        if (Native.GetWindowRect(hwnd, out var actual) &&
            (Math.Abs(actual.Left - leftPx) > 1 || Math.Abs(actual.Top - topPx) > 1))
            Native.SetWindowPos(hwnd, IntPtr.Zero, leftPx, topPx, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }
}

/// <summary>按显示器独立判断前台窗口是否独占/无边框全屏或最大化。</summary>
internal sealed class FullscreenWatcher : IDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly StringBuilder _cls = new(128);
    private Occlusion _last = Occlusion.None;
    private IntPtr _targetMonitor;

    public event Action<Occlusion>? Changed;
    public Occlusion Mode { get; private set; } = Occlusion.None;

    public IntPtr TargetMonitor
    {
        get => _targetMonitor;
        set { if (_targetMonitor != value) { _targetMonitor = value; Poll(); } }
    }

    public FullscreenWatcher()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _timer.Tick += (_, _) => Poll();
        _timer.Start();
    }

    private void Poll()
    {
        var now = Detect(_targetMonitor);
        if (now == _last) return;
        _last = Mode = now;
        Log.Write($"occlusion={now}");
        Changed?.Invoke(now);
    }

    private Occlusion Detect(IntPtr targetMon)
    {
        IntPtr fg = Native.GetForegroundWindow();
        IntPtr fgMon = fg != IntPtr.Zero ? Native.MonitorFromWindow(fg, Native.MONITOR_DEFAULTTONEAREST) : IntPtr.Zero;
        bool sameMon = targetMon == IntPtr.Zero || fgMon == IntPtr.Zero || fgMon == targetMon;

        if (sameMon && Native.SHQueryUserNotificationState(out int quns) == 0 && quns is 2 or 3 or 4)
            return Occlusion.Fullscreen;
        if (fg == IntPtr.Zero || !sameMon) return Occlusion.None;

        Native.GetWindowThreadProcessId(fg, out uint pid);
        if (pid == (uint)Environment.ProcessId) return Occlusion.None;

        _cls.Clear();
        Native.GetClassName(fg, _cls, _cls.Capacity);
        if (_cls.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Windows.UI.Core.CoreWindow")
            return Occlusion.None;

        int style = Native.GetWindowLong(fg, Native.GWL_STYLE);
        if ((style & Native.WS_MAXIMIZE) != 0) return Occlusion.Maximized;
        if ((style & Native.WS_CAPTION) == Native.WS_CAPTION) return Occlusion.None;

        if (Native.DwmGetWindowAttribute(fg, 9, out var wr, Marshal.SizeOf<Native.RECT>()) != 0 && !Native.GetWindowRect(fg, out wr))
            return Occlusion.None;

        var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfo(fgMon, ref mi)) return Occlusion.None;
        var mr = mi.rcMonitor;
        return wr.Left <= mr.Left && wr.Top <= mr.Top && wr.Right >= mr.Right && wr.Bottom >= mr.Bottom
            ? Occlusion.Fullscreen : Occlusion.None;
    }

    public void Dispose() => _timer.Stop();
}
