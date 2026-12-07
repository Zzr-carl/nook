using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;

namespace Nook;

public partial class App : Application
{
    public static Color AccentColor { get; private set; } = Color.FromRgb(0xE9, 0xB8, 0x72);
    public static bool HoverToOpen { get; set; } = true;

    private Mutex? _mutex;
    private EventWaitHandle? _activate;
    private DrawerManager? _manager;
    private TrayHost? _tray;

    public static void ApplyAccent(string? hex)
    {
        try
        {
            if (ColorConverter.ConvertFromString(hex) is not Color c) return;
            AccentColor = c;
            var r = Current.Resources;
            r["Accent"] = new SolidColorBrush(c);
            r["AccentColor"] = c;
            r["AccentSoft"] = new SolidColorBrush(Color.FromArgb(0x3D, c.R, c.G, c.B));
            r["AccentTileHover"] = new SolidColorBrush(Color.FromArgb(0x1A, c.R, c.G, c.B));
            r["AccentTileBorder"] = new SolidColorBrush(Color.FromArgb(0x44, c.R, c.G, c.B));
            r["AccentBarFade"] = new SolidColorBrush(Color.FromArgb(0x80, c.R, c.G, c.B));
            r["AccentBarPinned"] = new SolidColorBrush(Color.FromArgb(0x4D, c.R, c.G, c.B));
            r["AccentHintBorder"] = new SolidColorBrush(Color.FromArgb(0x59, c.R, c.G, c.B));
        }
        catch (Exception ex) { Log.Write($"accent parse failed '{hex}': {ex.Message}"); }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        _mutex = new Mutex(true, "Nook.SingleInstance.v1", out bool isFirst);
        if (!isFirst)
        {
            try { if (EventWaitHandle.TryOpenExisting("Nook.Activate.v1", out var ev)) using (ev) ev.Set(); } catch { }
            Shutdown();
            return;
        }

        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, "Nook.Activate.v1");
        new Thread(() =>
        {
            while (true)
            {
                try { _activate.WaitOne(); } catch { return; }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _manager?.Rail?.Pulse();
                    _tray?.Say("Nook 已经在运行，把鼠标移到屏幕最顶端就能拉下抽屉。");
                }));
            }
        }) { IsBackground = true, Name = "Nook.Activate" }.Start();

        base.OnStartup(e);
        _manager = new DrawerManager();
        _tray = new TrayHost(_manager);
        _manager.Tray = _tray;
        _manager.Start();

        HandleCliArgs(e.Args);
    }

    private void HandleCliArgs(string[] args)
    {
        string? Arg(string flag, int offset = 1) { int i = Array.IndexOf(args, flag); return i >= 0 && i + offset < args.Length ? args[i + offset] : null; }

        if (Arg("--accent") is { } hex) { _manager!.SetAccent(hex); Shutdown(); return; }
        if (Arg("--autostart") is { } auto) { Nook.Startup.SetEnabled(auto == "on"); Shutdown(); return; }
        if (Arg("--backup") is { } bpath) { _manager!.BackupTo(bpath); Shutdown(); return; }
        if (Arg("--restore") is { } rpath) { _manager!.RestoreFrom(rpath); Shutdown(); return; }
        if (Arg("--reorder", 2) is { } deltaStr && Arg("--reorder") is { } dname)
        {
            var d = _manager!.State.Drawers.FirstOrDefault(x => x.Name == dname);
            if (d != null && int.TryParse(deltaStr, out int delta)) _manager.MoveDrawer(d, delta);
            Shutdown();
            return;
        }

        if (args.Contains("--capture"))
            _ = CaptureAsync(Arg("--capture") ?? Path.Combine(Path.GetTempPath(), "nook-shot.png"), Arg("--capture", 2), Arg("--capture", 3));
        if (args.Contains("--selftest")) _ = SelfTestAsync();
        if (args.Contains("--uicheck")) _ = UiCheckAsync();
        if (Arg("--perf") is { } pdrawer) _ = PerfAsync(pdrawer);
    }

    private async Task CaptureAsync(string outPath, string? name, string? size)
    {
        await Task.Delay(700);
        var d = (name == null ? null : _manager?.State.Drawers.FirstOrDefault(x => x.Name == name)) ?? _manager?.State.Drawers.FirstOrDefault();
        var w = d == null ? null : _manager?.GetOrCreatePanel(d);
        if (w != null)
        {
            var box = SystemParameters.WorkArea;
            await w.OpenPanelAsync(box.Left + box.Width / 2, box.Top + 15);
            await Task.Delay(600);
            if (size != null) { w.SetIconSize(size); await Task.Delay(400); }
            try { w.SavePng(outPath); } catch (Exception ex) { Log.Write("capture failed: " + ex); }
        }
        Shutdown();
    }

    private async Task PerfAsync(string name)
    {
        await Task.Delay(700);
        var d = _manager?.State.Drawers.FirstOrDefault(x => x.Name == name) ?? _manager?.State.Drawers.FirstOrDefault();
        if (d != null)
        {
            var w = _manager!.GetOrCreatePanel(d);
            var box = SystemParameters.WorkArea;
            await w.OpenPanelAsync(box.Left + box.Width / 2, box.Top + 15);
            await Task.Delay(900); w.ClosePanelNow(); await Task.Delay(300);
            await w.OpenPanelAsync(box.Left + box.Width / 2, box.Top + 15);
            await Task.Delay(900);
        }
        Shutdown();
    }

    private async Task UiCheckAsync()
    {
        await Task.Delay(800);
        if (_manager?.Rail is { } rail)
        {
            rail.ShowRail(); await Task.Delay(600);
            rail.OpenIndex(2); await Task.Delay(300);
            Log.Write($"uicheck panel vis={rail.OpenPanel?.IsVisible}");
            await Task.Delay(3200);
            rail.CloseOpenPanel(); await Task.Delay(300);
        }
        Shutdown();
    }

    private async Task SelfTestAsync()
    {
        await Task.Delay(400);
        string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string dir = Path.Combine(desk, "NookSelfTestDir");
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "inner.txt"), "hello");
            if (ItemStore.TryMoveIn(dir, "selftest", out string stored))
            {
                var entry = new ItemData { Path = stored, OriginalPath = dir };
                bool ok = ItemStore.MoveBack(entry) && Directory.Exists(dir) && File.Exists(Path.Combine(dir, "inner.txt"));
                Log.Write(ok ? "selftest PASS" : "selftest FAIL");
            }
        }
        catch (Exception ex) { Log.Write("selftest FAIL: " + ex.Message); }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            try { string f = ItemStore.FolderFor("selftest"); if (Directory.Exists(f) && !Directory.EnumerateFileSystemEntries(f).Any()) Directory.Delete(f); } catch { }
        }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _manager?.Dispose();
        _tray?.Dispose();
        _mutex?.Dispose();
        Log.Flush();
        base.OnExit(e);
    }
}
