using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Nook;

public partial class DrawerWindow : Window
{
    private const string ItemFormat = "NookItemIndex";
    public const string DragDrawerFormat = "NookDragDrawerId";
    public const string DragPathFormat = "NookDragItemPath";
    public const string DragPathsFormat = "NookDragItemPaths";

    private readonly ObservableCollection<DrawerItem> _items = new();
    private readonly DrawerItem _addTile = new("", isAddTile: true);
    private readonly DrawerData _data;
    private readonly DrawerManager _manager;
    private readonly DispatcherTimer _collapseWatch;

    private MonitorMetrics _monitor = MonitorHelper.Primary();
    private DispatcherTimer? _glassWatch;
    private bool _expanded, _opening, _renaming, _migrated, _pendingCollapse, _draggingOut, _internalDrop, _glassBusy, _hasGlassSig;
    private bool _itemsDirty = true;
    private int _animVersion, _selectionAnchor = -1, _glassSig;
    private double _anchorXPx;
    private DrawerItem? _dragCandidate, _deferSingleSelect;
    private Point _dragStart;
    private DateTime _dragEndedAt = DateTime.MinValue, _scrollPauseUntil = DateTime.MinValue;

    public DrawerData Data => _data;
    public bool IsPinned => _data.Pinned;
    public bool IsExpanded => _expanded;
    public bool SuppressAutoCollapse { get; set; }

    public DrawerWindow(DrawerData data, DrawerManager manager)
    {
        _data = data;
        _manager = manager;
        InitializeComponent();
        ItemsHost.ItemsSource = _items;

        IsVisibleChanged += (_, _) => { if (IsVisible && !_expanded && !_opening) Dispatcher.BeginInvoke(new Action(Hide)); };
        GlassShell.SizeChanged += (_, _) => UpdateClip();
        SizeChanged += (_, _) => UpdateClip();

        _collapseWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
        _collapseWatch.Tick += (_, _) =>
        {
            if (Mouse.LeftButton == MouseButtonState.Pressed) return;
            _collapseWatch.Stop();
            if (_pendingCollapse && _expanded && !SuppressAutoCollapse && !_data.Pinned) _ = CollapseAsync();
            _pendingCollapse = false;
        };

        AllowDrop = true;
        Drop += OnDrop;
        DragOver += OnDragOver;
        DragEnter += (_, e) =>
        {
            _pendingCollapse = false; _collapseWatch.Stop();
            if (!e.Data.GetDataPresent(ItemFormat)) DropHint.Visibility = Visibility.Visible;
        };
        DragLeave += (_, _) =>
        {
            DropHint.Visibility = InsertMarker.Visibility = Visibility.Collapsed;
            ArmCollapseWhenReleased();
        };

        Deactivated += (_, _) =>
        {
            if (!_expanded || SuppressAutoCollapse || _renaming || _data.Pinned) return;
            if (_draggingOut || (DateTime.Now - _dragEndedAt).TotalMilliseconds < 400) return;
            if (Mouse.LeftButton == MouseButtonState.Pressed) { ArmCollapseWhenReleased(); return; }
            _ = CollapseAsync("deactivated");
        };

        PreviewKeyDown += OnPreviewKeyDown;
        SourceInitialized += (_, _) =>
        {
            Native.HideFromAltTab(this);
            Native.HideFromCapture(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        };
    }

    private void ArmCollapseWhenReleased()
    {
        if (!_expanded || SuppressAutoCollapse || _data.Pinned || _draggingOut || (DateTime.Now - _dragEndedAt).TotalMilliseconds < 400) return;
        _pendingCollapse = true; _collapseWatch.Stop(); _collapseWatch.Start();
    }

    public void ApplyTopmost() => Topmost = _data.Pinned || _manager.State.AlwaysOnTop;

    public void TogglePinned()
    {
        _data.Pinned = !_data.Pinned;
        _manager.Save();
        ApplyTopmost();
        ApplyPinnedVisual();
        if (!_data.Pinned && _expanded && !IsActive) _ = CollapseAsync("unpin");
    }

    private void ApplyPinnedVisual()
    {
        AccentBar.Height = _data.Pinned ? 24 : 15;
        AccentBar.Width = _data.Pinned ? 3.5 : 3;
        HairlineBorder.BorderBrush = _data.Pinned
            ? new SolidColorBrush(Color.FromArgb(0x4D, App.AccentColor.R, App.AccentColor.G, App.AccentColor.B))
            : (Brush)FindResource("Hairline");
    }

    public void RefreshAccent()
    {
        var c = App.AccentColor;
        AccentStopTop.Color = Color.FromRgb(c.R, c.G, c.B);
        AccentStopBottom.Color = Color.FromArgb(0x80, c.R, c.G, c.B);
        ApplyPinnedVisual();
    }

    public void InitializePanel()
    {
        Width = 680; Height = 500; Left = Top = -6000;
        ApplyTopmost(); RefreshAccent();
        _glassWatch ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(110) };
        _glassWatch.Tick += (_, _) => RefreshGlassAsync();
    }

    private (double w, double h) MeasurePanel(Rect workDip)
    {
        var m = CardMetrics.For(_data.IconSize);
        int rows = Math.Max(1, (int)Math.Ceiling((_data.Items.Count + 1) / 6.0));
        return (24 + 6 * (m.CardWidth + 2), Math.Clamp(88 + rows * (m.CardHeight + 2), 180, Math.Max(220, workDip.Height - 140)));
    }

    private int ClampLeftPx(double centerXPx, double wPx)
    {
        double m = 12 * _monitor.ScaleX;
        return (int)Math.Round(Math.Clamp(centerXPx - wPx / 2.0, _monitor.WorkPx.Left + m, Math.Max(_monitor.WorkPx.Left + m, _monitor.WorkPx.Right - m - wPx)));
    }

    internal void GlideToPx(double centerXPx)
    {
        _anchorXPx = centerXPx;
        var dpi = VisualTreeHelper.GetDpi(this);
        double left = ClampLeftPx(centerXPx, Width * _monitor.ScaleX) / (dpi.DpiScaleX > 0 ? dpi.DpiScaleX : _monitor.ScaleX);
        var anim = new DoubleAnimation(Left, left, TimeSpan.FromMilliseconds(180)) { EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut } };
        anim.Completed += (_, _) => { BeginAnimation(LeftProperty, null); Left = left; };
        BeginAnimation(LeftProperty, anim);
    }

    private void ResizeToContent()
    {
        if (!_expanded) return;
        var fresh = MonitorHelper.FromHandle(_monitor.Handle);
        if (fresh.Handle != IntPtr.Zero) _monitor = fresh;
        var (w, h) = MeasurePanel(_monitor.WorkDip);
        int leftPx = ClampLeftPx(_anchorXPx, w * _monitor.ScaleX);
        int curTopPx = MonitorHelper.TryGetWindowRectPx(this, out _, out int ry, out _, out _) ? ry : (int)Math.Round(Top * _monitor.ScaleY);
        int topPx = (int)Math.Round(Math.Min(curTopPx, _monitor.WorkPx.Bottom - h * _monitor.ScaleY - 12 * _monitor.ScaleY));
        MonitorHelper.PlaceWindowPx(this, leftPx, topPx, w, h, _monitor);
        RootGrid.Clip = new RectangleGeometry(new Rect(0, 0, w, h));
        UpdateClip();
    }

    public Task OpenPanelAsync(double centerX, double top, MonitorMetrics? monitor = null)
    {
        var mon = monitor ?? MonitorHelper.Primary();
        return OpenPanelPxAsync(centerX * mon.ScaleX, (int)Math.Round(top * mon.ScaleY), mon);
    }

    public async Task OpenPanelPxAsync(double centerXPx, int topPx, MonitorMetrics monitor)
    {
        if (_expanded) return;
        int version = ++_animVersion;
        _monitor = monitor;
        _anchorXPx = centerXPx;

        var (w, h) = MeasurePanel(_monitor.WorkDip);
        int capW = Math.Max(1, (int)Math.Round(w * _monitor.ScaleX));
        int capH = Math.Max(1, (int)Math.Round(h * _monitor.ScaleY));
        int capX = ClampLeftPx(centerXPx, capW);
        int capY = (int)Math.Round(Math.Min(topPx, _monitor.WorkPx.Bottom - capH - 12 * _monitor.ScaleY));

        var bg = await Task.Run(() => (img: Glass.Capture(capX, capY, capW, capH, out int sig, _glassSig, false), sig));
        if (version != _animVersion) return;
        if (bg.img != null) { _glassSig = bg.sig; _hasGlassSig = true; Backdrop.Source = bg.img; }

        RootGrid.Opacity = 0;
        MonitorHelper.PlaceWindowPx(this, capX, capY, w, h, _monitor);
        if (_itemsDirty) LoadItems(loadIcons: false); else UpdateLabels();

        _opening = true; Show();
        MonitorHelper.PlaceWindowPx(this, capX, capY, w, h, _monitor);
        _expanded = true; _opening = false;
        UpdateClip();
        ExpandedLayer.Visibility = Visibility.Visible; ExpandedLayer.Opacity = 1; ExpandedLayer.RenderTransform = null;

        var geo = new RectangleGeometry(new Rect(0, 0, w, 0));
        RootGrid.Clip = geo;
        var icons = LoadIconsAsync();
        await Task.WhenAll(AnimateClip(geo, new Rect(0, 0, w, h), 300), Animate(RootGrid, OpacityProperty, 1, 170));
        await icons;
        if (version != _animVersion) return;

        RootGrid.Clip = null;
        Native.SetTopmost(this);
        _glassWatch?.Start();
    }

    public async void ClosePanelNow()
    {
        if (!_expanded) return;
        _expanded = false;
        int version = ++_animVersion;
        _glassWatch?.Stop();
        _hasGlassSig = false;
        try
        {
            var geo = new RectangleGeometry(new Rect(0, 0, Width, Height));
            RootGrid.Clip = geo;
            await Task.WhenAll(AnimateClip(geo, new Rect(0, 0, Width, 0), 170), Animate(RootGrid, OpacityProperty, 0, 170));
        }
        catch { }
        if (version != _animVersion) return;
        RootGrid.Clip = null;
        ExpandedLayer.Visibility = Visibility.Collapsed;
        Hide();
    }

    private Task CollapseAsync(string reason = "") { if (_expanded) ClosePanelNow(); return Task.CompletedTask; }

    private static Task AnimateClip(RectangleGeometry geo, Rect to, int ms)
    {
        var tcs = new TaskCompletionSource();
        var anim = new RectAnimation(geo.Rect, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut } };
        anim.Completed += (_, _) => { geo.BeginAnimation(RectangleGeometry.RectProperty, null); geo.Rect = to; tcs.TrySetResult(); };
        geo.BeginAnimation(RectangleGeometry.RectProperty, anim);
        return tcs.Task;
    }

    private static Task Animate(DependencyObject target, DependencyProperty prop, double to, int ms)
    {
        var tcs = new TaskCompletionSource();
        double from = 0; try { from = Convert.ToDouble(target.GetValue(prop)); } catch { }
        var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut } };
        anim.Completed += (_, _) => { if (target is IAnimatable a) a.BeginAnimation(prop, null); target.SetValue(prop, to); tcs.TrySetResult(); };
        if (target is IAnimatable an) an.BeginAnimation(prop, anim); else tcs.TrySetResult();
        return tcs.Task;
    }

    private async void RefreshGlassAsync()
    {
        if (!_expanded || _glassBusy || !IsVisible || _draggingOut || DateTime.Now < _scrollPauseUntil) return;
        if (!MonitorHelper.TryGetWindowRectPx(this, out int x, out int y, out int w, out int h)) return;
        _glassBusy = true;
        try
        {
            int prev = _glassSig; bool hasPrev = _hasGlassSig;
            var sw = Stopwatch.StartNew();
            var res = await Task.Run(() => (img: Glass.Capture(x, y, w, h, out int sig, prev, hasPrev), sig));
            sw.Stop();
            int ms = (int)Math.Clamp(sw.ElapsedMilliseconds * 5, 90, 320);
            if (_glassWatch != null && Math.Abs(_glassWatch.Interval.TotalMilliseconds - ms) > 25)
                _glassWatch.Interval = TimeSpan.FromMilliseconds(ms);
            if (res.img != null && _expanded) { _glassSig = res.sig; _hasGlassSig = true; Backdrop.Source = res.img; }
        }
        catch { }
        finally { _glassBusy = false; }
    }

    private void ItemsScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.VerticalChange) > 0.1) _scrollPauseUntil = DateTime.Now.AddMilliseconds(220);
    }

    private void HeaderBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_data.Pinned || e.ClickCount != 1 || _renaming) return;
        try { DragMove(); _monitor = MonitorHelper.FromWindow(this); _hasGlassSig = false; RefreshGlassAsync(); } catch { }
    }

    private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => ClearSelection();

    private void UpdateClip()
    {
        double r = _expanded ? 26 : 23, w = GlassShell.ActualWidth, h = GlassShell.ActualHeight;
        if (w <= 0 || h <= 0) return;
        GlassShell.Clip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
        GlassShell.CornerRadius = HairlineBorder.CornerRadius = new CornerRadius(r);
    }

    public void SavePng(string path) => Native.SaveVisualPng(RootGrid, ActualWidth, ActualHeight, path);

    // ==================== 数据与图标 ====================

    private void LoadItems(bool loadIcons = true)
    {
        if (!_migrated) { _migrated = true; TakeInEntries(_data.Items.ToArray(), reload: false); }
        _items.Clear();
        _selectionAnchor = -1;
        var m = CardMetrics.For(_data.IconSize);
        foreach (var item in _data.Items.Where(i => !string.IsNullOrWhiteSpace(i.Path)))
        {
            var card = new DrawerItem(item.Path, iconCache: item.IconCache, metrics: m, originalPath: item.OriginalPath);
            if (IconMemory.Get(IconMemory.KeyFor(item.IconCache, item.Path)) is { } cached) card.Icon = cached;
            _items.Add(card);
        }
        _addTile.MetricsOverride(m);
        _items.Add(_addTile);
        _itemsDirty = false;
        UpdateLabels();
        if (loadIcons) _ = LoadIconsAsync();
    }

    private async Task LoadIconsAsync()
    {
        var snap = _items.Where(i => !i.IsAddTile).ToArray();
        if (snap.Length == 0) return;
        await Task.Run(() =>
        {
            var batch = new List<(DrawerItem item, ImageSource? src, bool missing, string? name)>(8);
            void Flush()
            {
                if (batch.Count == 0) return;
                var copy = batch.ToArray(); batch.Clear();
                Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                {
                    foreach (var (it, src, miss, name) in copy)
                    {
                        if (src != null) it.Icon = src;
                        if (it.IsMissing != miss) it.IsMissing = miss;
                        if (!string.IsNullOrEmpty(name)) it.Name = name;
                    }
                }), DispatcherPriority.Background);
            }

            foreach (var it in snap)
            {
                ImageSource? src = null; bool missing = false; string? name = null;
                try
                {
                    if (ShellItem.IsShellPath(it.Path)) name = DrawerItem.ResolveAndCacheShellName(it.Path);
                    else missing = !File.Exists(it.Path) && !Directory.Exists(it.Path);

                    if (it.Icon == null)
                    {
                        string key = IconMemory.KeyFor(it.IconCachePath, it.Path);
                        src = IconMemory.Get(key) ?? IconSnapshot.Load(it.IconCachePath);
                        if (src == null)
                        {
                            string? s = ShortcutIcon.ResolveSource(it.Path);
                            src = (s != null ? IconProvider.Get(s) : null) ?? IconProvider.Get(it.Path);
                        }
                        IconMemory.Put(key, src);
                    }
                }
                catch { }
                if (src != null || missing != it.IsMissing || !string.IsNullOrEmpty(name)) batch.Add((it, src, missing, name));
                if (batch.Count >= 8) Flush();
            }
            Flush();
        });
    }

    private void UpdateLabels()
    {
        TitleText.Text = _data.Name;
        SubTitleText.Text = _data.Items.Count == 0 ? "拖入程序，或点 ＋" : $"{_data.Items.Count} 项";
    }

    private ItemData? FindEntry(string path) =>
        _data.Items.FirstOrDefault(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase));

    private void AddPaths(IEnumerable<string> paths, bool moveFromDesktop = true)
    {
        int added = 0;
        var stuck = new List<string>();
        foreach (string raw in paths.Where(s => !string.IsNullOrWhiteSpace(s)))
        {
            string path = raw.Trim().Replace('/', '\\');
            if ((!ShellItem.IsShellPath(path) && !File.Exists(path) && !Directory.Exists(path)) || FindEntry(path) != null) continue;
            var entry = new ItemData { Path = path, IconCache = IconSnapshot.Capture(path, _data.Id) };
            if (moveFromDesktop && DesktopIcon.IsOnDesktop(path))
            {
                if (ItemStore.TryMoveIn(path, _data.Id, out string stored)) { entry.OriginalPath = path; entry.Path = stored; }
                else stuck.Add(Path.GetFileName(path));
            }
            _data.Items.Add(entry);
            added++;
        }
        if (added == 0) return;
        _manager.Save(); LoadItems();
        if (stuck.Count > 0)
            MessageBox.Show(this, "这些项目搬不进抽屉（程序可能正在运行，文件被占用）：\n\n" + string.Join("\n", stuck) + "\n\n已作为快捷引用保留，关闭程序后右键选「从桌面收进抽屉」即可。", "Nook", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>统一的移除/还原逻辑：onlyMovedIn=true 只处理已搬入的文件，false 处理所有选中项。</summary>
    private void EvictEntries(IEnumerable<ItemData> entries, bool onlyMovedIn)
    {
        int count = 0;
        var stuck = new List<string>();
        foreach (var e in entries.ToArray())
        {
            if (onlyMovedIn && string.IsNullOrEmpty(e.OriginalPath)) continue;
            if (!ItemStore.MoveBack(e)) { stuck.Add(Path.GetFileName(e.Path)); continue; }
            IconSnapshot.Delete(e.IconCache);
            _data.Items.Remove(e);
            count++;
        }
        if (count > 0) { _manager.Save(); LoadItems(); }
        if (stuck.Count > 0)
            MessageBox.Show(this, "以下项目无法还原回原位置（文件可能被占用），已保留在抽屉中以免丢失：\n\n" + string.Join("\n", stuck), "Nook", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>统一的桌面收纳逻辑（迁移、单项、批量、全部共用）。</summary>
    private void TakeInEntries(IEnumerable<ItemData> entries, bool reload = true)
    {
        int moved = 0;
        foreach (var e in entries.ToArray())
        {
            if (!string.IsNullOrEmpty(e.OriginalPath) || !DesktopIcon.IsOnDesktop(e.Path)) continue;
            if (ItemStore.TryMoveIn(e.Path, _data.Id, out string stored)) { e.OriginalPath = e.Path; e.Path = stored; moved++; }
        }
        if (moved == 0) return;
        _manager.Save();
        if (reload) LoadItems();
    }

    internal void SetIconSize(string size)
    {
        if (_data.IconSize == size) return;
        _data.IconSize = size; _manager.Save();
        ResizeToContent(); LoadItems(); UpdateLayout();
    }

    private void RecaptureIcon(DrawerItem item)
    {
        if (FindEntry(item.Path) is not { } e) return;
        IconSnapshot.Delete(e.IconCache);
        e.IconCache = IconSnapshot.Capture(e.Path, _data.Id);
        IconMemory.Clear(); _manager.Save(); LoadItems();
    }

    private void SnapshotIcons()
    {
        int n = 0;
        foreach (var e in _data.Items)
            if ((string.IsNullOrEmpty(e.IconCache) || !File.Exists(e.IconCache)) && IconSnapshot.Capture(e.Path, _data.Id) is { } p)
            { e.IconCache = p; n++; }
        if (n > 0) { _manager.Save(); LoadItems(); }
    }

    public void ReloadIcons() { _itemsDirty = true; if (_expanded) LoadItems(); }

    private void AddViaDialog()
    {
        var d = new OpenFileDialog { Title = "选择要放进抽屉的程序", Multiselect = true, Filter = "程序与快捷方式|*.lnk;*.exe;*.bat;*.cmd;*.url;*.appref-ms|所有文件|*.*" };
        if (d.ShowDialog(this) == true) AddPaths(d.FileNames);
    }

    // ==================== 菜单 ====================

    private void Panel_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var m = NewMenu();
        AddDrawerCommonItems(m);
        m.Items.Add(NewItem("新建抽屉", () => _manager.CreateDrawer()));
        m.Items.Add(CheckItem(_data.Pinned ? "取消固定" : "固定", _data.Pinned, TogglePinned));
        m.Items.Add(NewItem("删除此抽屉", ConfirmDelete));
        m.Items.Add(Sep());
        m.Items.Add(NewItem("退出 Nook", () => Application.Current.Shutdown()));
        ShowMenu(m); e.Handled = true;
    }

    private void MenuBtn_Click(object sender, MouseButtonEventArgs e)
    {
        var m = NewMenu();
        AddDrawerCommonItems(m);
        int idx = _manager.State.Drawers.IndexOf(_data), total = _manager.State.Drawers.Count;
        var left = NewItem("在轨道上左移", () => _manager.MoveDrawer(_data, -1)); left.IsEnabled = idx > 0;
        var right = NewItem("在轨道上右移", () => _manager.MoveDrawer(_data, 1)); right.IsEnabled = idx >= 0 && idx < total - 1;
        m.Items.Add(left); m.Items.Add(right); m.Items.Add(Sep());
        m.Items.Add(NewItem("新建抽屉", () => _manager.CreateDrawer()));
        m.Items.Add(NewItem("删除此抽屉", ConfirmDelete)); m.Items.Add(Sep());
        m.Items.Add(NewItem("把桌面项目都收进来", () => TakeInEntries(_data.Items)));
        m.Items.Add(NewItem("补抓缺失图标", SnapshotIcons)); m.Items.Add(Sep());
        m.Items.Add(CheckItem("小图标", _data.IconSize == "small", () => SetIconSize("small")));
        m.Items.Add(CheckItem("中图标", _data.IconSize == "medium", () => SetIconSize("medium")));
        m.Items.Add(CheckItem("大图标", _data.IconSize == "large", () => SetIconSize("large")));
        m.Items.Add(NewItem("全部还原到桌面", () => EvictEntries(_data.Items, onlyMovedIn: true))); m.Items.Add(Sep());
        m.Items.Add(NewItem("收起", () => _ = CollapseAsync("menu")));
        ShowMenu(m); e.Handled = true;
    }

    private void AddDrawerCommonItems(ContextMenu m)
    {
        m.Items.Add(NewItem("重命名", BeginRename));
        m.Items.Add(NewItem("添加程序…", AddViaDialog));
        m.Items.Add(NewItem("从桌面批量收纳…", () => _manager.ShowImportWindow(_data)));
        m.Items.Add(Sep());
    }

    private void ShowMenu(ContextMenu m, UIElement? target = null)
    {
        m.PlacementTarget = target ?? this; m.Placement = PlacementMode.MousePoint;
        m.Opened += (_, _) => SuppressAutoCollapse = true;
        m.Closed += (_, _) => SuppressAutoCollapse = false;
        m.IsOpen = true;
    }

    private ContextMenu NewMenu() => new() { Style = (Style)FindResource("NookMenu") };
    private Separator Sep() => new() { Style = (Style)FindResource("NookSeparator") };
    private static MenuItem NewItem(string h, Action a) { var i = new MenuItem { Header = h }; i.Click += (_, _) => a(); return i; }
    private static MenuItem CheckItem(string h, bool c, Action a) { var i = new MenuItem { Header = h, IsCheckable = true, IsChecked = c }; i.Click += (_, _) => a(); return i; }

    private void ConfirmDelete()
    {
        if (MessageBox.Show(this, $"删除抽屉「{_data.Name}」？\n\n抽屉里的程序快捷方式不会被删除，只是从这个抽屉里移除。", "Nook", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
            _manager.DeleteDrawer(_data);
    }

    // ==================== 卡片交互、多选与键盘 ====================

    private List<DrawerItem> SelectedItems() => _items.Where(i => !i.IsAddTile && i.IsSelected).ToList();
    private IEnumerable<ItemData> SelectedEntries(IEnumerable<DrawerItem> items) => items.Select(i => FindEntry(i.Path)).Where(e => e != null)!;
    private void ClearSelection() { foreach (var i in _items) i.IsSelected = false; _selectionAnchor = -1; }
    private void SelectOnly(DrawerItem item) { foreach (var i in _items) i.IsSelected = ReferenceEquals(i, item); _selectionAnchor = _items.IndexOf(item); }

    private void SelectRange(int from, int to)
    {
        int max = _items.Count - (_items.Count > 0 && _items[^1].IsAddTile ? 2 : 1);
        if (max < 0) return;
        int lo = Math.Clamp(Math.Min(from, to), 0, max), hi = Math.Clamp(Math.Max(from, to), 0, max);
        for (int i = 0; i < _items.Count; i++) _items[i].IsSelected = !_items[i].IsAddTile && i >= lo && i <= hi;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_expanded || _renaming) return;
        int count = _items.Count - (_items.Count > 0 && _items[^1].IsAddTile ? 1 : 0);

        if (e.Key == Key.Escape) { if (SelectedItems().Count > 1) ClearSelection(); else _ = CollapseAsync("esc"); e.Handled = true; return; }
        if (e.Key == Key.A && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        { for (int i = 0; i < count; i++) _items[i].IsSelected = true; if (count > 0) _selectionAnchor = 0; e.Handled = true; return; }
        if (count <= 0) return;

        if (e.Key == Key.Enter) { var s = SelectedItems(); if (s.Count > 0) { OpenItems(s); e.Handled = true; } return; }
        if (e.Key == Key.Delete) { var s = SelectedItems(); if (s.Count > 0) { EvictEntries(SelectedEntries(s), onlyMovedIn: false); e.Handled = true; } return; }

        int delta = e.Key switch { Key.Left => -1, Key.Right => 1, Key.Up => -6, Key.Down => 6, Key.Home => int.MinValue, Key.End => int.MaxValue, _ => 0 };
        if (delta == 0) return;
        int cur = Enumerable.Range(0, count).LastOrDefault(i => _items[i].IsSelected, -1);
        int next = delta == int.MinValue ? 0 : delta == int.MaxValue ? count - 1 : cur < 0 ? 0 : Math.Clamp(cur + delta, 0, count - 1);

        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && _selectionAnchor >= 0) SelectRange(_selectionAnchor, next);
        else SelectOnly(_items[next]);
        if (ItemsHost.ItemContainerGenerator.ContainerFromIndex(next) is FrameworkElement fe) fe.BringIntoView();
        e.Handled = true;
    }

    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not DrawerItem item) return;
        if (item.IsAddTile) { AddViaDialog(); e.Handled = true; return; }
        if (e.ClickCount == 2) { OpenItem(item); e.Handled = true; return; }

        int idx = _items.IndexOf(item);
        _deferSingleSelect = null;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && _selectionAnchor >= 0 && idx >= 0) SelectRange(_selectionAnchor, idx);
        else if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) { item.IsSelected = !item.IsSelected; if (idx >= 0) _selectionAnchor = idx; }
        else if (item.IsSelected && SelectedItems().Count > 1) _deferSingleSelect = item;
        else SelectOnly(item);

        _dragCandidate = item; _dragStart = e.GetPosition(this); Focus(); e.Handled = true;
    }

    private void Card_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragCandidate == null || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _dragStart.X) < 8 && Math.Abs(p.Y - _dragStart.Y) < 8) return;

        var item = _dragCandidate; _dragCandidate = _deferSingleSelect = null;
        int index = _items.IndexOf(item);
        if (index < 0) return;

        var batch = item.IsSelected ? SelectedItems() : new List<DrawerItem> { item };
        if (batch.Count == 0) batch.Add(item);
        string[] paths = batch.Select(x => x.Path).ToArray();

        _draggingOut = true; _internalDrop = false; DropHint.Visibility = Visibility.Collapsed;
        var data = new DataObject();
        if (batch.Count == 1) data.SetData(ItemFormat, index);
        data.SetData(DragDrawerFormat, _data.Id);
        data.SetData(DragPathFormat, item.Path);
        data.SetData(DragPathsFormat, paths);
        data.SetData(DataFormats.FileDrop, paths);

        DragDropEffects effect = DragDropEffects.None;
        try { effect = DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Move | DragDropEffects.Copy); }
        catch { }
        finally { _draggingOut = false; _dragEndedAt = DateTime.Now; InsertMarker.Visibility = Visibility.Collapsed; }

        if (!_internalDrop && effect == DragDropEffects.Move)
        {
            int removed = 0;
            foreach (string dp in paths.Where(x => !_manager.WasMovedToAnotherDrawer(x)))
                if (FindEntry(dp) is { } tracked) { IconSnapshot.Delete(tracked.IconCache); _data.Items.Remove(tracked); removed++; }
            if (removed > 0) { _manager.Save(); LoadItems(); }
        }
    }

    private void Card_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _dragCandidate = null;
        if (_deferSingleSelect != null) { SelectOnly(_deferSingleSelect); _deferSingleSelect = null; }
    }

    private void Card_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not DrawerItem item) return;
        if (item.IsAddTile) { e.Handled = true; return; }
        if (!item.IsSelected) SelectOnly(item);

        var sel = SelectedItems();
        var entries = SelectedEntries(sel).ToList();
        var m = NewMenu();

        if (sel.Count > 1)
        {
            m.Items.Add(NewItem($"打开选中的 {sel.Count} 项", () => OpenItems(sel)));
            if (entries.Any(x => !string.IsNullOrEmpty(x.OriginalPath)))
                m.Items.Add(NewItem($"将选中的 {sel.Count} 项还原到桌面", () => EvictEntries(entries, onlyMovedIn: true)));
            if (entries.Any(x => string.IsNullOrEmpty(x.OriginalPath) && DesktopIcon.IsOnDesktop(x.Path)))
                m.Items.Add(NewItem("将选中项从桌面收进抽屉", () => TakeInEntries(entries)));
            m.Items.Add(Sep());
            m.Items.Add(NewItem($"从抽屉移除选中的 {sel.Count} 项", () => EvictEntries(entries, onlyMovedIn: false)));
        }
        else
        {
            m.Items.Add(NewItem("打开", () => OpenItem(item)));
            if (!ShellItem.IsShellPath(item.Path) && Path.GetExtension(item.Path).ToLowerInvariant() is ".exe" or ".lnk" or ".bat" or ".cmd" or ".msi" or ".ps1")
                m.Items.Add(NewItem("以管理员身份运行", () => OpenItem(item, asAdmin: true)));
            if (!ShellItem.IsShellPath(item.Path))
                m.Items.Add(NewItem("在资源管理器中显示", () => { try { Process.Start("explorer.exe", $"/select,\"{item.Path}\""); } catch { } }));
            var ed = entries.FirstOrDefault();
            if (ed != null && !string.IsNullOrEmpty(ed.OriginalPath))
                m.Items.Add(NewItem("还原到桌面（移出抽屉）", () => EvictEntries(new[] { ed }, onlyMovedIn: true)));
            else if (ed != null && DesktopIcon.IsOnDesktop(item.Path))
                m.Items.Add(NewItem("从桌面收进抽屉", () => TakeInEntries(new[] { ed })));
            m.Items.Add(Sep());
            m.Items.Add(NewItem("重新抓取图标", () => RecaptureIcon(item)));
            if (ed != null) m.Items.Add(NewItem("从抽屉移除", () => EvictEntries(new[] { ed }, onlyMovedIn: false)));
        }
        ShowMenu(m, fe); e.Handled = true;
    }

    private void OpenItems(IEnumerable<DrawerItem> items)
    {
        bool any = false;
        foreach (var i in items.Where(x => !x.IsAddTile)) { OpenItem(i, collapseAfter: false); any = true; }
        if (any && !_data.Pinned) _ = CollapseAsync();
    }

    private void OpenItem(DrawerItem item, bool asAdmin = false, bool collapseAfter = true)
    {
        if (item.IsAddTile) { AddViaDialog(); return; }
        string path = item.Path;
        try
        {
            if (ShellItem.IsShellPath(path)) ShellItem.Open(path);
            else
            {
                var psi = new ProcessStartInfo(path) { UseShellExecute = true };
                if (asAdmin) psi.Verb = "runas";
                Process.Start(psi);
            }
            if (collapseAfter && !_data.Pinned) _ = CollapseAsync();
        }
        catch (Exception ex)
        {
            Log.Write($"open FAILED: {item.Name} | {ex.Message}");
            if (!asAdmin && FindEntry(path)?.OriginalPath is { Length: > 0 } orig && File.Exists(orig))
                try { Process.Start(new ProcessStartInfo(orig) { UseShellExecute = true }); } catch { }
        }
    }

    // ==================== 拖入与排序 ====================

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(ItemFormat))
        {
            e.Effects = DragDropEffects.Move;
            int at = ResolveInsertIndex(e.GetPosition(ItemsHost));
            int anchor = Math.Min(at, _items.Count - 1);
            if (anchor >= 0 && ItemsHost.ItemContainerGenerator.ContainerFromIndex(anchor) is FrameworkElement fe)
            {
                var o = fe.TranslatePoint(new Point(0, 0), ItemsHost);
                Canvas.SetLeft(InsertMarker, (at > anchor ? o.X + fe.RenderSize.Width : o.X) - 1.5);
                Canvas.SetTop(InsertMarker, o.Y + 12);
                InsertMarker.Visibility = Visibility.Visible;
            }
            DropHint.Visibility = Visibility.Collapsed;
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop) || ShellDrop.HasIdList(e.Data))
        { e.Effects = DragDropEffects.Copy; InsertMarker.Visibility = Visibility.Collapsed; }
        else e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private int ResolveInsertIndex(Point p)
    {
        for (int i = 0; i < _items.Count; i++)
        {
            if (ItemsHost.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement fe) continue;
            var r = new Rect(fe.TranslatePoint(new Point(0, 0), ItemsHost), fe.RenderSize);
            if (p.Y < r.Top) return i;
            if (r.Contains(p)) return p.X >= r.Left + r.Width / 2 ? i + 1 : i;
        }
        return _items.Count;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        DropHint.Visibility = InsertMarker.Visibility = Visibility.Collapsed;
        _pendingCollapse = false; _collapseWatch.Stop();

        if (e.Data.GetDataPresent(ItemFormat))
        {
            _internalDrop = true; e.Effects = DragDropEffects.Move;
            if (e.Data.GetData(ItemFormat) is int from)
            {
                int at = Math.Min(ResolveInsertIndex(e.GetPosition(ItemsHost)), _data.Items.Count);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (from < 0 || from >= _data.Items.Count || at == from || at == from + 1) return;
                    var it = _data.Items[from]; _data.Items.RemoveAt(from);
                    _data.Items.Insert(Math.Clamp(at > from ? at - 1 : at, 0, _data.Items.Count), it);
                    _manager.Save(); LoadItems();
                }));
            }
            return;
        }

        var incoming = new List<string>();
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files) incoming.AddRange(files);
        incoming.AddRange(ShellDrop.Read(e.Data));
        if (incoming.Count > 0) AddPaths(incoming);
    }

    // ==================== 重命名 ====================

    private void TitleText_Click(object sender, MouseButtonEventArgs e) { BeginRename(); e.Handled = true; }

    private void BeginRename()
    {
        if (!_expanded) return;
        _renaming = true; TitleEditor.Text = _data.Name;
        TitleText.Visibility = Visibility.Collapsed; TitleEditor.Visibility = Visibility.Visible;
        TitleEditor.Focus(); TitleEditor.SelectAll();
    }

    private void CommitRename()
    {
        if (!_renaming) return;
        _renaming = false;
        string name = TitleEditor.Text.Trim();
        if (name.Length > 0 && name != _data.Name) { _data.Name = name; _manager.Save(); }
        TitleEditor.Visibility = Visibility.Collapsed; TitleText.Visibility = Visibility.Visible;
        UpdateLabels();
    }

    private void TitleEditor_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { CommitRename(); e.Handled = true; }
        else if (e.Key == Key.Escape) { _renaming = false; TitleEditor.Visibility = Visibility.Collapsed; TitleText.Visibility = Visibility.Visible; e.Handled = true; }
    }

    private void TitleEditor_LostFocus(object sender, RoutedEventArgs e) => CommitRename();
}
