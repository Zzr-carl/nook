using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace Nook;

public sealed class TrayHost : IDisposable
{
    private readonly DrawerManager _manager;
    private readonly WinForms.NotifyIcon _icon;
    private readonly ContextMenu _menu;
    private Window? _anchor;
    private AccentWindow? _accentWin;
    private ImportWindow? _importWin;
    private bool _autostartCached, _disposed;

    public TrayHost(DrawerManager manager)
    {
        _manager = manager;
        _menu = new ContextMenu { Style = (Style)Application.Current.FindResource("NookMenu") };
        _icon = new WinForms.NotifyIcon { Icon = BuildIcon(), Visible = true, Text = "Nook" };
        _icon.MouseUp += OnTrayMouseUp;
        _ = Task.Run(() => _autostartCached = Startup.IsEnabled);
    }

    private void EnsureAnchor()
    {
        if (_anchor != null) return;
        _anchor = new Window
        {
            Width = 1, Height = 1, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, ShowActivated = false, Background = System.Windows.Media.Brushes.Transparent, Left = -300, Top = -300
        };
        _anchor.Show();
        _menu.PlacementTarget = _anchor;
    }

    public void ShowAccentWindow()
    {
        if (_accentWin == null || !_accentWin.IsLoaded) _accentWin = new AccentWindow(_manager);
        _accentWin.Show(); _accentWin.Activate();
    }

    public void ShowImportWindow(DrawerData? preferred = null)
    {
        if (_importWin is { IsLoaded: true }) { _importWin.Activate(); return; }
        _importWin = new ImportWindow(_manager, preferred);
        _importWin.Show(); _importWin.Activate();
    }

    private void OnTrayMouseUp(object? sender, WinForms.MouseEventArgs e)
    {
        if (e.Button == WinForms.MouseButtons.Left) { _manager.ShowRail(); return; }
        if (e.Button != WinForms.MouseButtons.Right) return;
        Rebuild(); EnsureAnchor();
        _menu.Placement = PlacementMode.MousePoint;
        _menu.IsOpen = true;
    }

    public void Rebuild()
    {
        _menu.Items.Clear();
        Add("显示顶部抽屉轨", () => _manager.ShowRail());
        Sep();
        foreach (var d in _manager.State.Drawers) Add($"{d.Name}  ·  {d.Items.Count}", () => _manager.OpenDrawer(d));
        Sep();
        Add("新建抽屉", () => _manager.CreateDrawer());
        Add("从桌面批量收纳…", () => ShowImportWindow());
        Add("把抽屉里的文件还原到桌面", () => _manager.RestoreAllToDesktop());
        Sep();
        Add("备份抽屉配置…", BackupDrawers);
        Add("从备份恢复…", RestoreDrawers);
        Sep();
        Toggle("开机自启", _autostartCached, () =>
        {
            bool target = !_autostartCached;
            if (Startup.SetEnabled(target)) _autostartCached = target;
            else MessageBox.Show("设置开机自启计划任务失败，可能被安全软件拦截了。", "Nook");
        });
        Add("主题色…", ShowAccentWindow);
        Toggle("移开鼠标就收起", _manager.State.CloseOnLeave, () => _manager.SetCloseOnLeave(!_manager.State.CloseOnLeave));
        Toggle("始终显示顶部轨", _manager.State.RailAlwaysVisible, () => _manager.SetRailAlwaysVisible(!_manager.State.RailAlwaysVisible));
        Toggle("悬停即展开", App.HoverToOpen, () => _manager.SetHoverToOpen(!App.HoverToOpen));
        Toggle("始终置顶", _manager.State.AlwaysOnTop, () => _manager.SetTopmostAll(!_manager.State.AlwaysOnTop));
        Sep();
        Add("打开数据目录", () => { try { Directory.CreateDirectory(Store.DataDir); Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Store.DataDir}\"") { UseShellExecute = true }); } catch { } });
        Add("查看运行日志", () => { try { Log.Flush(); if (File.Exists(Log.FilePath)) Process.Start(new ProcessStartInfo(Log.FilePath) { UseShellExecute = true }); else MessageBox.Show("当前还没有运行日志文件。", "Nook"); } catch { } });
        Sep();
        Add("退出 Nook", () => Application.Current.Shutdown());
    }

    private void Add(string header, Action click) { var m = new MenuItem { Header = header }; m.Click += (_, _) => click(); _menu.Items.Add(m); }
    private void Toggle(string header, bool isChecked, Action click) { var m = new MenuItem { Header = header, IsCheckable = true, IsChecked = isChecked }; m.Click += (_, _) => click(); _menu.Items.Add(m); }
    private void Sep() => _menu.Items.Add(new Separator { Style = (Style)Application.Current.FindResource("NookSeparator") });

    private void BackupDrawers()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "备份抽屉配置（不含原文件本体）", FileName = BackupService.SuggestName(),
            DefaultExt = ".zip", Filter = "Nook 备份|*.zip",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (dlg.ShowDialog() != true) return;
        _manager.SnapshotAllIcons();
        string? path = _manager.BackupTo(dlg.FileName);
        Notify(path == null ? "备份失败，详情见日志" : "备份完成（仅含抽屉结构与图标快照，不含原文件本体）\n" + path,
               path == null ? WinForms.ToolTipIcon.Error : WinForms.ToolTipIcon.Info);
    }

    private void RestoreDrawers()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "从备份恢复", Filter = "Nook 备份|*.zip",
            InitialDirectory = Directory.Exists(BackupService.AutoDir) ? BackupService.AutoDir : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (dlg.ShowDialog() != true) return;
        string info = BackupService.ReadManifest(dlg.FileName) ?? "（无法读取清单）";
        if (MessageBox.Show($"即将用这个备份替换当前的抽屉配置（仅恢复抽屉分组、设置与图标快照，不会修改原文件本体）：\n\n{info}\n\n当前状态会先自动另存一份。继续？",
                "Nook", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        bool done = _manager.RestoreFrom(dlg.FileName);
        Notify(done ? "恢复完成" : "恢复失败，详情见日志", done ? WinForms.ToolTipIcon.Info : WinForms.ToolTipIcon.Error);
    }

    public void Say(string text) => Notify(text, WinForms.ToolTipIcon.Info);

    private void Notify(string text, WinForms.ToolTipIcon icon)
    {
        try { _icon.BalloonTipTitle = "Nook"; _icon.BalloonTipText = text; _icon.BalloonTipIcon = icon; _icon.ShowBalloonTip(4000); } catch { }
    }

    private static Drawing.Icon BuildIcon()
    {
        try
        {
            using var s = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/nook.ico"))?.Stream;
            if (s != null) { int w = WinForms.SystemInformation.SmallIconSize.Width; return new Drawing.Icon(s, w, w); }
        }
        catch { }
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        { g.Clear(Drawing.Color.Transparent); using var b = new Drawing.SolidBrush(Drawing.Color.FromArgb(244, 245, 247)); g.FillRectangle(b, 4, 6, 24, 20); }
        return Drawing.Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _icon.Visible = false;
        _icon.Dispose();
    }
}
