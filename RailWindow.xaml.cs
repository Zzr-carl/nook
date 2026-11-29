using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing = System.Drawing;

namespace Nook
{
    /// <summary>
    /// 顶部边缘轨。平时藏在屏幕外，鼠标推到任意显示器最顶边才滑下来。
    /// 悬停某根刻度展开对应抽屉；鼠标离开面板就收回。
    /// </summary>
    public partial class RailWindow : Window
    {
        private const double BarHeight = 22;
        private const double SlotWidth = 32;
        private const double LeftPad = 16;

        private const int DwellMs = 550;
        private const int AwayCloseMs = 420;
        private const int HideRailMs = 900;

        private static readonly SolidColorBrush TickIdleBrush = CreateFrozenBrush(Color.FromArgb(0x38, 0xF4, 0xF5, 0xF7));
        private SolidColorBrush _tickActiveBrush = CreateFrozenBrush(App.AccentColor);
        private DropShadowEffect _tickGlowEffect = CreateFrozenGlow(App.AccentColor);

        private readonly DrawerManager _manager;
        private readonly DispatcherTimer _poll;
        private readonly FullscreenWatcher _fullscreen;
        private readonly List<Border> _ticks = new();

        private MonitorMetrics _monitor;
        private bool _revealed;
        private int _hoverIndex = -1;
        private int _openIndex = -1;
        private DateTime _hoverSince;
        private DateTime _leaveSince = DateTime.MinValue;
        private DateTime _peekFrom = DateTime.MinValue;
        private bool _externalDrag;

        /// <summary>收起后短暂别再响应顶边唤出，否则滑出动画里会被再次叫出，来回抽。</summary>
        private DateTime _suppressPeekUntil = DateTime.MinValue;
        private bool _leftWasDown;
        private Drawing.Point _outsidePressAtPx;
        private DateTime _outsidePressTime = DateTime.MinValue;
        private DateTime _graceUntil = DateTime.MinValue;

        private DrawerWindow? _open;
        private HintWindow? _hint;

        private bool _pressed;
        private bool _dragging;
        private System.Windows.Point _pressAt;
        private DateTime _pressAtClock;
        private int _pressIndex = -1;
        private int _dragFrom = -1;
        private int _dragTarget = -1;

        public RailWindow(DrawerManager manager)
        {
            _manager = manager;
            _monitor = MonitorHelper.Primary();
            InitializeComponent();
            RebuildAccentBrushes();

            _fullscreen = new FullscreenWatcher { TargetMonitor = _monitor.Handle };
            _fullscreen.Changed += mode => Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    if (mode == Occlusion.None) return;

                    // 刚切到"顶部被占"时先把东西收干净；全屏游戏连固定面板一并让位
                    HideRail(true);
                    HideHint();
                    if (mode == Occlusion.Fullscreen) _manager.CloseAllExpandedPanels();
                    else ClosePanelNow();
                }));

            _poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(55) };
            _poll.Tick += (_, _) => Poll();

            Loaded += (_, _) => { Rebuild(); PlaceHidden(); _poll.Start(); Reveal(); };
            Closed += (_, _) => Cleanup();
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

            AllowDrop = true;
            DragOver += Rail_DragOver;
            DragLeave += Rail_DragLeave;
            Drop += Rail_Drop;

            MouseMove += Rail_MouseMove;
            MouseLeftButtonUp += Rail_MouseUp;
            MouseLeave += (_, _) => { if (!_pressed) DragMarker.Visibility = Visibility.Collapsed; };
            // 松手时系统会先收回捕获，此时不能清状态，否则 MouseUp 拿不到这次点击。
            // 只有"还按着却丢了捕获"（切窗口等）才算中断。
            LostMouseCapture += (_, _) =>
            {
                if (Mouse.LeftButton == MouseButtonState.Pressed) ResetDrag();
            };
            SourceInitialized += (_, _) => WindowStyleHelper.HideFromAltTab(this);
        }

        public void Cleanup()
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _poll.Stop();
            _fullscreen.Dispose();
        }

        private void OnDisplaySettingsChanged(object? sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _monitor = MonitorHelper.Primary();
                _fullscreen.TargetMonitor = _monitor.Handle;
                ClosePanelNow();
                HideHint();
                PlaceOnMonitor(_monitor, _revealed);
                Log.Write("display settings changed: re-anchored rail");
            }));
        }

        private static SolidColorBrush CreateFrozenBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private static DropShadowEffect CreateFrozenGlow(Color c)
        {
            var fx = new DropShadowEffect
            {
                Color = c,
                BlurRadius = 14,
                ShadowDepth = 0,
                Opacity = 0.55
            };
            fx.Freeze();
            return fx;
        }

        private void RebuildAccentBrushes()
        {
            _tickActiveBrush = CreateFrozenBrush(App.AccentColor);
            _tickGlowEffect = CreateFrozenGlow(App.AccentColor);
        }

        private Rect Work => _monitor.WorkDip;

        private double RailWidth => LeftPad * 2 + _ticks.Count * SlotWidth;

        // ==================== 位置 ====================

        private void PlaceOnMonitor(MonitorMetrics mon, bool revealed)
        {
            _monitor = mon;
            _fullscreen.TargetMonitor = mon.Handle;

            double w = RailWidth;
            int targetLeftPx = (int)Math.Round(mon.WorkPx.Left + (mon.WorkPx.Width - w * mon.ScaleX) / 2.0);
            int targetTopPx = (int)Math.Round(revealed ? mon.WorkPx.Top : mon.WorkPx.Top - BarHeight * mon.ScaleY);

            // 先通过物理坐标切屏触发 PerMonitorV2 DPI 更新，再写 DIP 尺寸位置
            MonitorHelper.MoveWindowToPx(this, targetLeftPx, targetTopPx);

            Width = w;
            Height = BarHeight;
            Left = mon.WorkDip.Left + (mon.WorkDip.Width - w) / 2.0;
            Top = revealed ? mon.WorkDip.Top : mon.WorkDip.Top - BarHeight;
        }

        private void PlaceHidden() => PlaceOnMonitor(_monitor, false);

        private void SwitchMonitorIfNeeded(MonitorMetrics mon)
        {
            if (mon.Handle == _monitor.Handle) return;
            PlaceOnMonitor(mon, _revealed);
        }

        private void Reveal()
        {
            if (_revealed) return;
            _revealed = true;
            MoveTo(Work.Top, 100);
        }

        private bool AlwaysVisible => _manager.State.RailAlwaysVisible;

        /// <summary>true = 鼠标离开就收；false = 点了别处才收。</summary>
        private bool CloseOnLeave => _manager.State.CloseOnLeave;

        private void HideRail(bool force = false)
        {
            if (!force && AlwaysVisible) return;
            if (!_revealed) return;
            _revealed = false;
            _leaveSince = DateTime.MinValue;
            Highlight(-1);
            HideHint();
            MoveTo(Work.Top - BarHeight, 240);
        }

        private void MoveTo(double top, int ms)
        {
            var anim = new DoubleAnimation(Top, top, TimeSpan.FromMilliseconds(ms))
            {
                EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
            };

            anim.Completed += (_, _) =>
            {
                BeginAnimation(TopProperty, null);
                Top = top;
            };

            BeginAnimation(TopProperty, anim);
        }

        // ==================== 刻度 ====================

        /// <summary>换色后重刷刻度高亮，让当前悬停的刻度立刻换上新色。</summary>
        public void RefreshAccent()
        {
            RebuildAccentBrushes();
            Highlight(_hoverIndex);
        }

        public void Rebuild()
        {
            Ticks.Children.Clear();
            _ticks.Clear();

            _hoverIndex = -1;
            _openIndex = _open != null ? _manager.State.Drawers.IndexOf(_open.Data) : -1;

            foreach (var drawer in _manager.State.Drawers)
            {
                var tick = new Border
                {
                    Width = 5,
                    Height = 13,
                    CornerRadius = new CornerRadius(0, 0, 2, 2),
                    Background = TickIdleBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Top,
                    IsHitTestVisible = false
                };

                // 3px 的线太细抓不住，外面套一个整格的透明热区来接鼠标
                var cell = new Border
                {
                    Width = SlotWidth,
                    Height = BarHeight,
                    Background = Brushes.Transparent,
                    Cursor = System.Windows.Input.Cursors.Hand,
                    Child = tick
                };

                int slot = _ticks.Count;
                cell.MouseLeftButtonDown += (_, e) => BeginTickPress(slot, e);

                Ticks.Children.Add(cell);
                _ticks.Add(tick);
            }

            if (_openIndex >= _manager.State.Drawers.Count) ClosePanelNow();

            PlaceOnMonitor(_monitor, _revealed);
            Highlight(_hoverIndex);
        }

        private void Highlight(int index)
        {
            for (int i = 0; i < _ticks.Count; i++)
            {
                bool isPinnedOpen = i < _manager.State.Drawers.Count &&
                                    _manager.IsDrawerExpanded(_manager.State.Drawers[i].Id);
                bool on = i == index || i == _openIndex || isPinnedOpen;

                _ticks[i].Height = on ? 22 : 13;
                _ticks[i].Background = on ? _tickActiveBrush : TickIdleBrush;
                _ticks[i].Effect = on ? _tickGlowEffect : null;
            }
        }

        // ==================== 主循环 ====================

        private const int PeekDwellMs = 80;

        /// <summary>最大化时：光标在这个顶部带内就一直展开，不按动画中的轨道位置判断。</summary>
        private const double TopZoneHeight = 44;

        private void Poll()
        {
            var raw = System.Windows.Forms.Cursor.Position;
            var cursorMon = MonitorHelper.FromPoint(raw);

            // 轨未展开且无非固定面板打开时，跟随鼠标所在屏幕检测遮挡与唤出
            if (!_revealed && _open == null)
            {
                _fullscreen.TargetMonitor = cursorMon.Handle;
            }

            var occ = _fullscreen.Mode;

            // 真·全屏：彻底让位，连临时冒头都不给
            if (occ == Occlusion.Fullscreen)
            {
                if (_revealed) HideRail(true);
                HideHint();
                _manager.CloseAllExpandedPanels();
                _open = null;
                _openIndex = -1;
                _peekFrom = DateTime.MinValue;
                return;
            }

            bool atCursorTopEdge = raw.Y <= cursorMon.WorkPx.Top + 2;

            // 最大化：只有鼠标贴着最顶边停一下才临时冒出来
            if (occ == Occlusion.Maximized && !_revealed)
            {
                // 刚收起还在滑出动画里，别又把它叫出来
                if (DateTime.Now < _suppressPeekUntil) return;

                if (atCursorTopEdge)
                {
                    if (_peekFrom == DateTime.MinValue) _peekFrom = DateTime.Now;
                    else if ((DateTime.Now - _peekFrom).TotalMilliseconds >= PeekDwellMs)
                    {
                        _peekFrom = DateTime.MinValue;
                        SwitchMonitorIfNeeded(cursorMon);
                        Reveal();
                    }
                }
                else _peekFrom = DateTime.MinValue;

                return;
            }

            if (occ == Occlusion.Maximized) _peekFrom = DateTime.MinValue;

            if (_externalDrag)
            {
                _leaveSince = DateTime.MinValue;
                return;
            }

            if (_pressed || _dragging)
            {
                // 松手事件万一丢了，不能把状态卡死在这里。
                // 400ms 缓冲：正常松手的 MouseUp 早已到达，不会和它抢。
                if (Mouse.LeftButton == MouseButtonState.Released &&
                    (DateTime.Now - _pressAtClock).TotalMilliseconds > 400) ResetDrag();

                _leaveSince = DateTime.MinValue;
                return;
            }

            if (!_revealed)
            {
                if (atCursorTopEdge)
                {
                    SwitchMonitorIfNeeded(cursorMon);
                    Reveal();
                }
                else if (AlwaysVisible)
                {
                    Reveal();
                }
                return;
            }

            // 如果轨处于常驻但鼠标推到了另一块屏的顶边，把轨顺滑迁过去
            if (atCursorTopEdge && cursorMon.Handle != _monitor.Handle && _open == null)
            {
                SwitchMonitorIfNeeded(cursorMon);
            }

            // 物理像素命中：彻底免疫多屏混合 DPI 偏差
            bool overRail = _revealed && MonitorHelper.ContainsScreenPoint(this, raw);
            bool overPanel = IsOverAnyPanel(raw);

            if (overRail || overPanel) _leaveSince = DateTime.MinValue;
            else if (_leaveSince == DateTime.MinValue) _leaveSince = DateTime.Now;

            double localYDip = (raw.Y - _monitor.WorkPx.Top) / _monitor.ScaleY;
            double localXDip = raw.X / _monitor.ScaleX;

            // 最大化时：光标还在顶部带（含标题栏区域）就一直展开，别跟着动画位置抖。
            // 只有真正往下离开顶部带，才收起。
            if (occ == Occlusion.Maximized && localYDip > TopZoneHeight && !overPanel &&
                _leaveSince != DateTime.MinValue &&
                (DateTime.Now - _leaveSince).TotalMilliseconds >= 280)
            {
                _suppressPeekUntil = DateTime.Now.AddMilliseconds(280);
                HideRail(true);
                HideHint();
                ClosePanelNow();
                _leaveSince = DateTime.MinValue;
                return;
            }

            // 贴到最顶边只唤出轨；往下一丁点再开始计时，避免"只看一眼"就弹面板
            int index = (overRail && localYDip >= 5) ? IndexAt(localXDip) : -1;

            if (index != _hoverIndex)
            {
                _hoverIndex = index;
                _hoverSince = DateTime.Now;
                Highlight(index);

                if (index >= 0 && _open == null) ShowHint(index);
                else HideHint();
            }

            if (index >= 0 && App.HoverToOpen &&
                (DateTime.Now - _hoverSince).TotalMilliseconds >= DwellMs)
            {
                OpenIndex(index);
            }

            bool leftDown = (Native.GetAsyncKeyState(0x01) & 0x8000) != 0;

            // 按下瞬间记个起点：用来区分"点一下"和"按住拖东西"
            if (leftDown && !_leftWasDown)
            {
                _outsidePressAtPx = raw;
                _outsidePressTime = DateTime.Now;
            }

            bool draggingByMouse = leftDown &&
                (DateTime.Now - _outsidePressTime).TotalMilliseconds > 60 &&
                (Math.Abs(raw.X - _outsidePressAtPx.X) > 4 ||
                 Math.Abs(raw.Y - _outsidePressAtPx.Y) > 4);

            if (CloseOnLeave && _open != null && _leaveSince != DateTime.MinValue &&
                (DateTime.Now - _leaveSince).TotalMilliseconds >= AwayCloseMs &&
                DateTime.Now >= _graceUntil && !_open.IsPinned &&
                !draggingByMouse)   // 正拖着东西就别收，不然拖到一半没落点
            {
                ClosePanelNow();
                Highlight(_hoverIndex);
            }

            // 关掉"离开即收"后：松开鼠标时才判断——原地松开算点击外面，拖拽过就不算
            if (!CloseOnLeave && _open != null && !_open.IsPinned && !_pressed && !leftDown && _leftWasDown &&
                !overPanel && !overRail)
            {
                bool moved = Math.Abs(raw.X - _outsidePressAtPx.X) > 4 ||
                             Math.Abs(raw.Y - _outsidePressAtPx.Y) > 4;

                if (!moved)
                {
                    Log.Write("click outside: 收起面板");
                    ClosePanelNow();
                    Highlight(_hoverIndex);
                }
            }

            _leftWasDown = leftDown;

            if (!AlwaysVisible && !overRail && !overPanel && _leaveSince != DateTime.MinValue &&
                (DateTime.Now - _leaveSince).TotalMilliseconds >= HideRailMs)
            {
                HideRail();
            }
        }

        private bool IsOverAnyPanel(Drawing.Point raw)
        {
            if (_open != null && MonitorHelper.ContainsScreenPoint(_open, raw)) return true;

            foreach (var p in _manager.Panels)
            {
                if (p.IsExpanded && MonitorHelper.ContainsScreenPoint(p, raw))
                    return true;
            }

            return false;
        }

        private int IndexAt(double x)
        {
            double local = x - Left - LeftPad;
            if (local < 0) return -1;

            int i = (int)(local / SlotWidth);
            return i >= 0 && i < _ticks.Count ? i : -1;
        }

        private double TickCenter(int index) =>
            Left + LeftPad + index * SlotWidth + SlotWidth / 2;

        // ==================== 面板 ====================

        internal DrawerWindow? OpenPanel => _open;

        internal async void OpenIndex(int index)
        {
            if (index < 0 || index >= _manager.State.Drawers.Count) return;

            var data = _manager.State.Drawers[index];
            var window = _manager.GetOrCreatePanel(data);

            // 如果目标抽屉已经以固定态展开着，只需提到最前，不重复开关
            if (window.IsExpanded)
            {
                WindowStyleHelper.SetTopmost(window);
                if (!window.IsPinned)
                {
                    _open = window;
                    _openIndex = index;
                }
                Highlight(index);
                return;
            }

            // 已固定的旧抽屉保持展开（支持多抽屉同屏钉住）；只收起未固定的旧抽屉
            if (_open != null && !ReferenceEquals(_open, window))
            {
                if (!_open.IsPinned) _open.ClosePanelNow();
                _open = null;
                _openIndex = -1;
            }

            HideHint();

            // 预览卡是独立窗口，系统合成要一两帧才真正消失；
            // 不等这一下，它会被抓进面板背景里，看起来就是一块方形错乱。
            await Task.Delay(70);

            _open = window;
            _openIndex = index;

            // 不是悬停开的（比如从托盘点抽屉），先给 2.5 秒，否则下一秒就被判"离得远"收掉
            if (!MonitorHelper.ContainsScreenPoint(this, System.Windows.Forms.Cursor.Position))
            {
                _leaveSince = DateTime.MinValue;
                _graceUntil = DateTime.Now.AddMilliseconds(2500);
            }

            Highlight(index);

            try
            {
                await window.OpenPanelAsync(TickCenter(index), Work.Top + BarHeight, _monitor);
            }
            catch (Exception ex)
            {
                Log.Write("open panel failed: " + ex);
            }
        }

        private void ClosePanelNow()
        {
            if (_open != null && !_open.IsPinned)
                _open.ClosePanelNow();
            _open = null;
            _openIndex = -1;
        }

        // ==================== 跨抽屉拖放 ====================

        private void Rail_DragOver(object sender, DragEventArgs e)
        {
            bool ours = e.Data.GetDataPresent(DrawerWindow.DragDrawerFormat)
                     && (e.Data.GetDataPresent(DrawerWindow.DragPathsFormat)
                         || e.Data.GetDataPresent(DrawerWindow.DragPathFormat));

            if (!ours)
            {
                e.Effects = DragDropEffects.None;
                return;
            }

            e.Effects = DragDropEffects.Move;

            var p = e.GetPosition(this);
            int target = IndexAt(Left + p.X);

            if (target < 0 || string.Equals(e.Data.GetData(DrawerWindow.DragDrawerFormat) as string,
                    _manager.State.Drawers[target].Id, StringComparison.Ordinal))
            {
                DragMarker.Visibility = Visibility.Collapsed;
                return;
            }

            _externalDrag = true;
            HideHint();
            ShowMarker(target);
        }

        private void Rail_DragLeave(object sender, DragEventArgs e)
        {
            _externalDrag = false;
            DragMarker.Visibility = Visibility.Collapsed;
        }

        private void Rail_Drop(object sender, DragEventArgs e)
        {
            _externalDrag = false;
            DragMarker.Visibility = Visibility.Collapsed;

            if (e.Data.GetData(DrawerWindow.DragDrawerFormat) is not string fromId)
                return;

            string[]? paths = e.Data.GetData(DrawerWindow.DragPathsFormat) as string[];
            if ((paths == null || paths.Length == 0) &&
                e.Data.GetData(DrawerWindow.DragPathFormat) is string single)
            {
                paths = new[] { single };
            }

            if (paths == null || paths.Length == 0) return;

            int target = IndexAt(Left + e.GetPosition(this).X);
            if (target < 0 || target >= _manager.State.Drawers.Count) return;

            var to = _manager.State.Drawers[target];
            if (string.Equals(fromId, to.Id, StringComparison.Ordinal)) return;

            _manager.MoveItemsToDrawer(fromId, paths, to.Id);
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }

        private void ShowHint(int index)
        {
            if (index < 0 || index >= _manager.State.Drawers.Count) { HideHint(); return; }

            _hint ??= new HintWindow();
            _hint.ShowFor(_manager.State.Drawers[index], TickCenter(index), Work.Top + BarHeight + 8, Work);
        }

        private void HideHint() => _hint?.HideHint();

        // ==================== 点击 / 拖动排序 ====================

        private void BeginTickPress(int index, MouseButtonEventArgs e)
        {
            if (_manager.State.Drawers.Count == 0) return;

            _pressed = true;
            _pressIndex = index;
            _pressAt = e.GetPosition(this);
            _pressAtClock = DateTime.Now;

            CaptureMouse();
            e.Handled = true;
        }

        private void Rail_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_pressed) return;

            var p = e.GetPosition(this);

            if (!_dragging)
            {
                // 按下瞬间可能收到"上一个位置"的残留移动事件，先挡掉 120ms
                if ((DateTime.Now - _pressAtClock).TotalMilliseconds < 120) return;

                // 动过 5px 才算拖，否则一直等松手，当点击处理
                if (Math.Abs(p.X - _pressAt.X) < 5) return;

                _dragging = true;
                _dragFrom = _pressIndex;
                HideHint();
                _dragTarget = _pressIndex;

                ClosePanelNow();
                ShowMarker(_dragFrom);
                Log.Write($"drag begin idx={_dragFrom} dx={p.X - _pressAt.X:F1} pressX={_pressAt.X:F1} nowX={p.X:F1}");
            }

            int target = Math.Clamp(IndexAt(Left + p.X), 0, _manager.State.Drawers.Count - 1);
            if (target == _dragTarget) return;

            _dragTarget = target;
            ShowMarker(target);
        }

        private void Rail_MouseUp(object sender, MouseButtonEventArgs e)
        {
            Log.Write($"mouseup pressed={_pressed} dragging={_dragging} pressIdx={_pressIndex}");

            if (!_pressed) return;

            bool wasDragging = _dragging;
            int from = _dragFrom;
            int to = _dragTarget;
            int clicked = _pressIndex;

            ResetDrag();
            e.Handled = true;

            if (wasDragging)
            {
                Log.Write($"drag end {from}->{to}");

                if (from >= 0 && to >= 0 && from != to &&
                    from < _manager.State.Drawers.Count)
                {
                    _manager.MoveDrawer(_manager.State.Drawers[from], to - from);
                }
            }
            else if (clicked >= 0 && clicked < _manager.State.Drawers.Count)
            {
                // 没拖动 = 单击，直接展开这个抽屉
                OpenIndex(clicked);
            }
        }

        private void ResetDrag()
        {
            _pressed = false;
            _dragging = false;
            _pressIndex = -1;
            _dragFrom = _dragTarget = -1;

            if (IsMouseCaptured) ReleaseMouseCapture();
            DragMarker.Visibility = Visibility.Collapsed;
        }

        private void ShowMarker(int index)
        {
            DragMarker.Margin = new Thickness(LeftPad + index * SlotWidth - 1, 0, 0, 0);
            DragMarker.Visibility = Visibility.Visible;
        }

        /// <summary>抽屉换位后，把正开着的面板移到新刻度下方。</summary>
        public void Reanchor(DrawerData data)
        {
            if (_open == null) return;

            int index = _manager.State.Drawers.IndexOf(data);
            if (index < 0) { ClosePanelNow(); return; }

            _openIndex = index;
            _open.GlideTo(TickCenter(index));
        }

        public void CloseOpenPanel()
        {
            if (_open == null) return;
            _open.ClosePanelNow();
            _open = null;
            _openIndex = -1;
            Highlight(_hoverIndex);
        }

        public async void OpenFor(DrawerData data)
        {
            int index = _manager.State.Drawers.IndexOf(data);
            if (index < 0) return;

            Reveal();
            await System.Threading.Tasks.Task.Delay(200);
            OpenIndex(index);
        }

        public void SavePng(string path)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX),
                (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY),
                96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY,
                PixelFormats.Pbgra32);

            bitmap.Render(Root);

            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var fs = System.IO.File.Create(path);
            encoder.Save(fs);
        }

        public bool IsRevealed => _revealed;

        public void ShowRail() => Reveal();

        /// <summary>已经在运行时被再次启动：给出可见回应，而不是悄无声息。</summary>
        public void Pulse()
        {
            // 顶部被占时别强行冒出来，静默刷新即可
            if (_fullscreen.Mode != Occlusion.None) { RefreshAccent(); return; }

            Reveal();

            foreach (var tick in _ticks)
                tick.Background = _tickActiveBrush;

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Highlight(_hoverIndex);
            };
            timer.Start();
        }

        /// <summary>切换常驻后立即生效。</summary>
        public void ApplyAlwaysVisible()
        {
            if (AlwaysVisible) Reveal();
        }

        public void HideRailNow() => HideRail();
    }
}
