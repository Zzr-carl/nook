using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing = System.Drawing;

namespace Nook;

/// <summary>顶部边缘轨：支持多显示器/混 DPI 跟随、热插拔自动归位、悬停预览、拖动排序与跨抽屉拖放。</summary>
public partial class RailWindow : Window
{
    private const double BarHeight = 22, SlotWidth = 32, LeftPad = 16, TopZoneHeight = 44;
    private const int DwellMs = 550, AwayCloseMs = 420, HideRailMs = 900, PeekDwellMs = 80;

    private static readonly SolidColorBrush TickIdle = FrozenBrush(Color.FromArgb(0x38, 0xF4, 0xF5, 0xF7));
    private SolidColorBrush _tickActive = FrozenBrush(App.AccentColor);
    private DropShadowEffect _tickGlow = FrozenGlow(App.AccentColor);

    private readonly DrawerManager _manager;
    private readonly DispatcherTimer _poll;
    private readonly FullscreenWatcher _fullscreen;
    private readonly List<Border> _ticks = new();

    private MonitorMetrics _monitor, _lastPrimary;
    private HwndSource? _hwndSource;
    private DrawerWindow? _open;
    private HintWindow? _hint;

    private bool _revealed, _externalDrag, _leftWasDown, _pressed, _dragging;
    private int _hoverIndex = -1, _openIndex = -1, _pressIndex = -1, _dragFrom = -1, _dragTarget = -1, _reanchorGen;
    private DateTime _hoverSince, _leaveSince, _peekFrom, _suppressPeekUntil, _outsidePressTime, _graceUntil, _pressAtClock;
    private Drawing.Point _outsidePressAtPx;
    private Point _pressAt;

    public bool IsRevealed => _revealed;
    internal DrawerWindow? OpenPanel => _open;
    private bool AlwaysVisible => _manager.State.RailAlwaysVisible;
    private bool CloseOnLeave => _manager.State.CloseOnLeave;
    private double RailWidth => LeftPad * 2 + _ticks.Count * SlotWidth;

    public RailWindow(DrawerManager manager)
    {
        _manager = manager;
        _monitor = _lastPrimary = MonitorHelper.Primary();
        InitializeComponent();
        RefreshAccentBrushes();

        _fullscreen = new FullscreenWatcher { TargetMonitor = _monitor.Handle };
        _fullscreen.Changed += mode => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (mode == Occlusion.None) return;
            HideRail(true); HideHint();
            if (mode == Occlusion.Fullscreen) _manager.CloseAllExpandedPanels(); else ClosePanelNow();
        }));

        _poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(55) };
        _poll.Tick += (_, _) => Poll();

        Loaded += (_, _) => { Rebuild(); PlaceOnMonitor(_monitor, false); _poll.Start(); Reveal(); };
        Closed += (_, _) => Cleanup();
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        SystemEvents.UserPreferenceChanged += OnUserPrefChanged;

        AllowDrop = true;
        DragOver += Rail_DragOver;
        DragLeave += (_, _) => { _externalDrag = false; DragMarker.Visibility = Visibility.Collapsed; };
        Drop += Rail_Drop;
        MouseMove += Rail_MouseMove;
        MouseLeftButtonUp += Rail_MouseUp;
        MouseLeave += (_, _) => { if (!_pressed) DragMarker.Visibility = Visibility.Collapsed; };
        LostMouseCapture += (_, _) => { if (Mouse.LeftButton == MouseButtonState.Pressed) ResetDrag(); };
        SourceInitialized += (_, _) =>
        {
            Native.HideFromAltTab(this);
            _hwndSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _hwndSource?.AddHook(WndProc);
        };
    }

    public void Cleanup()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        SystemEvents.UserPreferenceChanged -= OnUserPrefChanged;
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        _poll.Stop();
        _fullscreen.Dispose();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x007E || (msg == 0x001A && wParam.ToInt64() == 0x002F)) ScheduleReanchorToPrimary();
        return IntPtr.Zero;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var fresh = MonitorHelper.FromHandle(_monitor.Handle);
            PlaceOnMonitor(fresh.Handle != IntPtr.Zero ? fresh : MonitorHelper.Primary(), _revealed);
        }));
    }

    private void OnDisplayChanged(object? s, EventArgs e) => ScheduleReanchorToPrimary();
    private void OnUserPrefChanged(object? s, UserPreferenceChangedEventArgs e) { if (e.Category == UserPreferenceCategory.Desktop) ScheduleReanchorToPrimary(); }

    private void ScheduleReanchorToPrimary()
    {
        int gen = ++_reanchorGen;
        void Apply()
        {
            if (gen != _reanchorGen) return;
            var primary = _lastPrimary = MonitorHelper.Primary();
            ClosePanelNow(); HideHint();
            PlaceOnMonitor(primary, _revealed);
        }
        Dispatcher.BeginInvoke(new Action(Apply));
        _ = Task.Delay(450).ContinueWith(_ => Dispatcher.BeginInvoke(new Action(Apply)));
        _ = Task.Delay(1200).ContinueWith(_ => Dispatcher.BeginInvoke(new Action(Apply)));
    }

    private static SolidColorBrush FrozenBrush(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    private static DropShadowEffect FrozenGlow(Color c) { var f = new DropShadowEffect { Color = c, BlurRadius = 14, ShadowDepth = 0, Opacity = 0.55 }; f.Freeze(); return f; }
    private void RefreshAccentBrushes() { _tickActive = FrozenBrush(App.AccentColor); _tickGlow = FrozenGlow(App.AccentColor); }
    private double RevealedTopDip() { var sy = VisualTreeHelper.GetDpi(this).DpiScaleY; return _monitor.WorkPx.Top / (sy > 0 ? sy : _monitor.ScaleY); }

    private void PlaceOnMonitor(MonitorMetrics mon, bool revealed)
    {
        _monitor = mon; _fullscreen.TargetMonitor = mon.Handle;
        double w = RailWidth;
        int lx = (int)Math.Round(mon.WorkPx.Left + (mon.WorkPx.Width - w * mon.ScaleX) / 2.0);
        int ty = (int)Math.Round(revealed ? mon.WorkPx.Top : mon.WorkPx.Top - BarHeight * mon.ScaleY);
        MonitorHelper.PlaceWindowPx(this, lx, ty, w, BarHeight, mon);
    }

    private void Reveal() { if (_revealed) return; _revealed = true; MoveTo(RevealedTopDip(), 100); }

    private void HideRail(bool force = false)
    {
        if ((!force && AlwaysVisible) || !_revealed) return;
        _revealed = false; _leaveSince = DateTime.MinValue;
        Highlight(-1); HideHint();
        MoveTo(RevealedTopDip() - BarHeight, 240);
    }

    private void MoveTo(double top, int ms)
    {
        var a = new DoubleAnimation(Top, top, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut } };
        a.Completed += (_, _) => { BeginAnimation(TopProperty, null); Top = top; };
        BeginAnimation(TopProperty, a);
    }

    public void RefreshAccent() { RefreshAccentBrushes(); Highlight(_hoverIndex); }

    public void Rebuild()
    {
        Ticks.Children.Clear(); _ticks.Clear();
        _hoverIndex = -1;
        _openIndex = _open != null ? _manager.State.Drawers.IndexOf(_open.Data) : -1;

        foreach (var _ in _manager.State.Drawers)
        {
            var tick = new Border { Width = 5, Height = 13, CornerRadius = new(0, 0, 2, 2), Background = TickIdle, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
            var cell = new Border { Width = SlotWidth, Height = BarHeight, Background = Brushes.Transparent, Cursor = Cursors.Hand, Child = tick };
            int slot = _ticks.Count;
            cell.MouseLeftButtonDown += (_, e) => BeginTickPress(slot, e);
            Ticks.Children.Add(cell); _ticks.Add(tick);
        }
        if (_openIndex >= _manager.State.Drawers.Count) ClosePanelNow();
        PlaceOnMonitor(_monitor, _revealed);
        Highlight(_hoverIndex);
    }

    private void Highlight(int index)
    {
        for (int i = 0; i < _ticks.Count; i++)
        {
            bool on = i == index || i == _openIndex || (i < _manager.State.Drawers.Count && _manager.IsDrawerExpanded(_manager.State.Drawers[i].Id));
            _ticks[i].Height = on ? 22 : 13;
            _ticks[i].Background = on ? _tickActive : TickIdle;
            _ticks[i].Effect = on ? _tickGlow : null;
        }
    }

    private void Poll()
    {
        var primary = MonitorHelper.Primary();
        if (primary != _lastPrimary) { _lastPrimary = primary; ScheduleReanchorToPrimary(); return; }
        var cur = MonitorHelper.FromHandle(_monitor.Handle);
        if (cur.Handle == IntPtr.Zero) PlaceOnMonitor(primary, _revealed);
        else if (cur != _monitor) PlaceOnMonitor(cur, _revealed);

        var raw = System.Windows.Forms.Cursor.Position;
        var cursorMon = MonitorHelper.FromPoint(raw);
        if (!_revealed && _open == null) _fullscreen.TargetMonitor = cursorMon.Handle;

        var occ = _fullscreen.Mode;
        if (occ == Occlusion.Fullscreen)
        {
            if (_revealed) HideRail(true);
            HideHint(); _manager.CloseAllExpandedPanels();
            _open = null; _openIndex = -1; _peekFrom = DateTime.MinValue;
            return;
        }

        bool atTop = raw.Y <= cursorMon.WorkPx.Top + 2;
        if (occ == Occlusion.Maximized && !_revealed)
        {
            if (DateTime.Now < _suppressPeekUntil) return;
            if (atTop)
            {
                if (_peekFrom == DateTime.MinValue) _peekFrom = DateTime.Now;
                else if ((DateTime.Now - _peekFrom).TotalMilliseconds >= PeekDwellMs)
                { _peekFrom = DateTime.MinValue; if (cursorMon != _monitor) PlaceOnMonitor(cursorMon, _revealed); Reveal(); }
            }
            else _peekFrom = DateTime.MinValue;
            return;
        }

        if (occ == Occlusion.Maximized) _peekFrom = DateTime.MinValue;
        if (_externalDrag) { _leaveSince = DateTime.MinValue; return; }
        if (_pressed || _dragging)
        {
            if (Mouse.LeftButton == MouseButtonState.Released && (DateTime.Now - _pressAtClock).TotalMilliseconds > 400) ResetDrag();
            _leaveSince = DateTime.MinValue;
            return;
        }

        if (!_revealed)
        {
            if (atTop) { if (cursorMon != _monitor) PlaceOnMonitor(cursorMon, false); Reveal(); }
            else if (AlwaysVisible) Reveal();
            return;
        }

        if (atTop && cursorMon != _monitor && _open == null) PlaceOnMonitor(cursorMon, _revealed);

        bool overRail = MonitorHelper.ContainsScreenPoint(this, raw);
        bool overPanel = (_open != null && MonitorHelper.ContainsScreenPoint(_open, raw))
                         || _manager.Panels.Any(p => p.IsExpanded && MonitorHelper.ContainsScreenPoint(p, raw));

        if (overRail || overPanel) _leaveSince = DateTime.MinValue;
        else if (_leaveSince == DateTime.MinValue) _leaveSince = DateTime.Now;

        double localYDip = (raw.Y - _monitor.WorkPx.Top) / _monitor.ScaleY;
        if (occ == Occlusion.Maximized && localYDip > TopZoneHeight && !overPanel && _leaveSince != DateTime.MinValue && (DateTime.Now - _leaveSince).TotalMilliseconds >= 280)
        {
            _suppressPeekUntil = DateTime.Now.AddMilliseconds(280);
            HideRail(true); HideHint(); ClosePanelNow(); _leaveSince = DateTime.MinValue;
            return;
        }

        int index = (overRail && localYDip >= 5) ? IndexAtScreenPx(raw.X) : -1;
        if (index != _hoverIndex)
        {
            _hoverIndex = index; _hoverSince = DateTime.Now; Highlight(index);
            if (index >= 0 && _open == null) ShowHint(index); else HideHint();
        }
        if (index >= 0 && App.HoverToOpen && (DateTime.Now - _hoverSince).TotalMilliseconds >= DwellMs) OpenIndex(index);

        bool leftDown = (Native.GetAsyncKeyState(0x01) & 0x8000) != 0;
        if (leftDown && !_leftWasDown) { _outsidePressAtPx = raw; _outsidePressTime = DateTime.Now; }
        bool moved = Math.Abs(raw.X - _outsidePressAtPx.X) > 4 || Math.Abs(raw.Y - _outsidePressAtPx.Y) > 4;
        bool draggingByMouse = leftDown && (DateTime.Now - _outsidePressTime).TotalMilliseconds > 60 && moved;

        if (CloseOnLeave && _open is { IsPinned: false } && _leaveSince != DateTime.MinValue && (DateTime.Now - _leaveSince).TotalMilliseconds >= AwayCloseMs && DateTime.Now >= _graceUntil && !draggingByMouse)
        { ClosePanelNow(); Highlight(_hoverIndex); }

        if (!CloseOnLeave && _open is { IsPinned: false } && !_pressed && !leftDown && _leftWasDown && !overPanel && !overRail && !moved)
        { ClosePanelNow(); Highlight(_hoverIndex); }

        _leftWasDown = leftDown;
        if (!AlwaysVisible && !overRail && !overPanel && _leaveSince != DateTime.MinValue && (DateTime.Now - _leaveSince).TotalMilliseconds >= HideRailMs) HideRail();
    }

    private int IndexAtLocalDip(double x) { double l = x - LeftPad; int i = l < 0 ? -1 : (int)(l / SlotWidth); return i >= 0 && i < _ticks.Count ? i : -1; }
    private int IndexAtScreenPx(int sx) { if (!MonitorHelper.TryGetWindowRectPx(this, out int rx, out _, out _, out _)) return -1; double s = VisualTreeHelper.GetDpi(this).DpiScaleX; return IndexAtLocalDip((sx - rx) / (s > 0 ? s : _monitor.ScaleX)); }

    private double TickCenterPx(int index)
    {
        double s = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double sx = s > 0 ? s : _monitor.ScaleX;
        double rx = MonitorHelper.TryGetWindowRectPx(this, out int x, out _, out _, out _) ? x : _monitor.WorkPx.Left + (_monitor.WorkPx.Width - RailWidth * _monitor.ScaleX) / 2.0;
        return rx + (LeftPad + index * SlotWidth + SlotWidth / 2.0) * sx;
    }

    private int RailBottomPx() => (int)Math.Round(_monitor.WorkPx.Top + BarHeight * _monitor.ScaleY);

    internal async void OpenIndex(int index)
    {
        if (index < 0 || index >= _manager.State.Drawers.Count) return;
        var win = _manager.GetOrCreatePanel(_manager.State.Drawers[index]);
        if (win.IsExpanded)
        {
            Native.SetTopmost(win);
            if (!win.IsPinned) { _open = win; _openIndex = index; }
            Highlight(index); return;
        }
        if (_open != null && !ReferenceEquals(_open, win)) { if (!_open.IsPinned) _open.ClosePanelNow(); _open = null; _openIndex = -1; }
        HideHint();
        await Task.Delay(70);
        _open = win; _openIndex = index;
        if (!MonitorHelper.ContainsScreenPoint(this, System.Windows.Forms.Cursor.Position)) { _leaveSince = DateTime.MinValue; _graceUntil = DateTime.Now.AddMilliseconds(2500); }
        Highlight(index);
        try { await win.OpenPanelPxAsync(TickCenterPx(index), RailBottomPx(), _monitor); } catch (Exception ex) { Log.Write("open panel failed: " + ex); }
    }

    private void ClosePanelNow() { if (_open is { IsPinned: false }) _open.ClosePanelNow(); _open = null; _openIndex = -1; }

    private void Rail_DragOver(object sender, DragEventArgs e)
    {
        bool ours = e.Data.GetDataPresent(DrawerWindow.DragDrawerFormat) && (e.Data.GetDataPresent(DrawerWindow.DragPathsFormat) || e.Data.GetDataPresent(DrawerWindow.DragPathFormat));
        if (!ours) { e.Effects = DragDropEffects.None; return; }
        e.Effects = DragDropEffects.Move;
        int target = IndexAtLocalDip(e.GetPosition(this).X);
        if (target < 0 || string.Equals(e.Data.GetData(DrawerWindow.DragDrawerFormat) as string, _manager.State.Drawers[target].Id, StringComparison.Ordinal))
        { DragMarker.Visibility = Visibility.Collapsed; return; }
        _externalDrag = true; HideHint(); ShowMarker(target);
    }

    private void Rail_Drop(object sender, DragEventArgs e)
    {
        _externalDrag = false; DragMarker.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DrawerWindow.DragDrawerFormat) is not string fromId) return;
        string[]? paths = e.Data.GetData(DrawerWindow.DragPathsFormat) as string[];
        if ((paths == null || paths.Length == 0) && e.Data.GetData(DrawerWindow.DragPathFormat) is string single) paths = new[] { single };
        int target = IndexAtLocalDip(e.GetPosition(this).X);
        if (paths == null || paths.Length == 0 || target < 0 || target >= _manager.State.Drawers.Count) return;
        var to = _manager.State.Drawers[target];
        if (fromId == to.Id) return;
        _manager.MoveItemsToDrawer(fromId, paths, to.Id);
        e.Effects = DragDropEffects.Move; e.Handled = true;
    }

    private void ShowHint(int index)
    {
        if (index < 0 || index >= _manager.State.Drawers.Count) { HideHint(); return; }
        _hint ??= new HintWindow();
        _hint.ShowForPx(_manager.State.Drawers[index], TickCenterPx(index), RailBottomPx() + (int)Math.Round(8 * _monitor.ScaleY), _monitor);
    }

    private void HideHint() => _hint?.HideHint();

    private void BeginTickPress(int index, MouseButtonEventArgs e)
    {
        if (_manager.State.Drawers.Count == 0) return;
        _pressed = true; _pressIndex = index; _pressAt = e.GetPosition(this); _pressAtClock = DateTime.Now;
        CaptureMouse(); e.Handled = true;
    }

    private void Rail_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_pressed) return;
        var p = e.GetPosition(this);
        if (!_dragging)
        {
            if ((DateTime.Now - _pressAtClock).TotalMilliseconds < 120 || Math.Abs(p.X - _pressAt.X) < 5) return;
            _dragging = true; _dragFrom = _dragTarget = _pressIndex;
            HideHint(); ClosePanelNow(); ShowMarker(_dragFrom);
        }
        int target = Math.Clamp(IndexAtLocalDip(p.X), 0, _manager.State.Drawers.Count - 1);
        if (target != _dragTarget) { _dragTarget = target; ShowMarker(target); }
    }

    private void Rail_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pressed) return;
        bool wasDrag = _dragging; int from = _dragFrom, to = _dragTarget, clicked = _pressIndex;
        ResetDrag(); e.Handled = true;
        if (wasDrag) { if (from >= 0 && to >= 0 && from != to && from < _manager.State.Drawers.Count) _manager.MoveDrawer(_manager.State.Drawers[from], to - from); }
        else if (clicked >= 0 && clicked < _manager.State.Drawers.Count) OpenIndex(clicked);
    }

    private void ResetDrag() { _pressed = _dragging = false; _pressIndex = _dragFrom = _dragTarget = -1; if (IsMouseCaptured) ReleaseMouseCapture(); DragMarker.Visibility = Visibility.Collapsed; }
    private void ShowMarker(int index) { DragMarker.Margin = new(LeftPad + index * SlotWidth - 1, 0, 0, 0); DragMarker.Visibility = Visibility.Visible; }

    public void Reanchor(DrawerData data)
    {
        if (_open == null) return;
        int i = _manager.State.Drawers.IndexOf(data);
        if (i < 0) { ClosePanelNow(); return; }
        _openIndex = i; _open.GlideToPx(TickCenterPx(i));
    }

    public void CloseOpenPanel() { if (_open == null) return; _open.ClosePanelNow(); _open = null; _openIndex = -1; Highlight(_hoverIndex); }
    public async void OpenFor(DrawerData data) { int i = _manager.State.Drawers.IndexOf(data); if (i < 0) return; Reveal(); await Task.Delay(200); OpenIndex(i); }
    public void ShowRail() => Reveal();
    public void ApplyAlwaysVisible() { if (AlwaysVisible) Reveal(); }

    public void Pulse()
    {
        if (_fullscreen.Mode != Occlusion.None) { RefreshAccent(); return; }
        Reveal();
        foreach (var t in _ticks) t.Background = _tickActive;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        timer.Tick += (_, _) => { timer.Stop(); Highlight(_hoverIndex); };
        timer.Start();
    }
}
