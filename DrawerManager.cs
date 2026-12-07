using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace Nook;

public sealed class DrawerManager
{
    private readonly Dictionary<string, DrawerWindow> _panels = new();
    private readonly Dictionary<string, DateTime> _justMoved = new(StringComparer.OrdinalIgnoreCase);

    public AppState State { get; private set; } = new();
    public TrayHost? Tray { get; set; }
    public RailWindow? Rail { get; private set; }
    public IEnumerable<DrawerWindow> Panels => _panels.Values;

    public void Start()
    {
        State = Store.Load();
        App.HoverToOpen = State.HoverToOpen;
        App.ApplyAccent(State.AccentColor);

        if (State.Drawers.Count == 0) { State.Drawers.Add(NewData("常用")); Save(); }

        Rail = new RailWindow(this);
        Rail.Show();
        Tray?.Rebuild();
        ScheduleIconFill();
        Log.Write("boot: 启动完成");
    }

    public bool WasMovedToAnotherDrawer(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        foreach (var (k, at) in _justMoved.ToArray())
            if ((DateTime.Now - at).TotalSeconds > 5) _justMoved.Remove(k);
        return _justMoved.ContainsKey(path);
    }

    public void MoveItemsToDrawer(string sourceId, IEnumerable<string> paths, string targetId)
    {
        if (sourceId == targetId) return;
        var source = State.Drawers.FirstOrDefault(d => d.Id == sourceId);
        var target = State.Drawers.FirstOrDefault(d => d.Id == targetId);
        if (source == null || target == null) return;

        int moved = 0;
        foreach (string path in paths.Where(p => !string.IsNullOrEmpty(p)))
        {
            var item = source.Items.FirstOrDefault(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase));
            if (item == null) continue;
            source.Items.Remove(item);
            if (!target.Items.Any(i => string.Equals(i.Path, item.Path, StringComparison.OrdinalIgnoreCase)))
                target.Items.Add(item);
            _justMoved[item.Path] = DateTime.Now;
            moved++;
        }

        if (moved == 0) return;
        Save();
        if (_panels.TryGetValue(sourceId, out var from)) from.ReloadIcons();
        if (_panels.TryGetValue(targetId, out var to)) to.ReloadIcons();
        Tray?.Rebuild();
    }

    public bool IsDrawerExpanded(string id) => _panels.TryGetValue(id, out var p) && p.IsExpanded;
    public void CloseAllExpandedPanels() { foreach (var p in _panels.Values) if (p.IsExpanded) p.ClosePanelNow(); }
    public void Dispose() => Rail?.Cleanup();
    public void Save() => Store.Save(State);
    private static DrawerData NewData(string name) => new() { Name = name, Width = 680, Height = 500 };

    public DrawerWindow GetOrCreatePanel(DrawerData data)
    {
        if (_panels.TryGetValue(data.Id, out var existing)) return existing;
        var w = new DrawerWindow(data, this);
        _panels[data.Id] = w;
        w.InitializePanel();
        return w;
    }

    public void CreateDrawer()
    {
        var data = NewData($"抽屉 {State.Drawers.Count + 1}");
        State.Drawers.Add(data);
        Save();
        Rail?.Rebuild();
        Rail?.ShowRail();
        Tray?.Rebuild();
        _ = Task.Delay(240).ContinueWith(_ => Application.Current.Dispatcher.Invoke(() => OpenDrawer(data)));
    }

    public DrawerData GetOrCreateDrawerByName(string name)
    {
        var existing = State.Drawers.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing != null) return existing;
        var created = NewData(name);
        State.Drawers.Add(created);
        return created;
    }

    public void CommitBatchImport()
    {
        if (State.Drawers.Count > 1)
            State.Drawers.RemoveAll(d => d.Name == "常用" && d.Items.Count == 0 && !_panels.ContainsKey(d.Id));
        Save();
        Rail?.Rebuild();
        Rail?.ShowRail();
        Tray?.Rebuild();
        foreach (var w in _panels.Values) w.ReloadIcons();
    }

    public void ShowImportWindow(DrawerData? preferred = null) => Tray?.ShowImportWindow(preferred);

    public void DeleteDrawer(DrawerData data)
    {
        var stuck = new List<string>();
        foreach (var item in data.Items.ToArray())
        {
            if (!ItemStore.MoveBack(item)) { stuck.Add(Path.GetFileName(item.Path)); continue; }
            IconSnapshot.Delete(item.IconCache);
            data.Items.Remove(item);
        }

        if (stuck.Count > 0)
        {
            Save();
            if (_panels.TryGetValue(data.Id, out var existing)) existing.ReloadIcons();
            Tray?.Rebuild();
            MessageBox.Show($"抽屉「{data.Name}」中以下项目无法还原（文件可能被占用），已保留以免丢失：\n\n{string.Join("\n", stuck)}", "Nook", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_panels.Remove(data.Id, out var w)) { w.ClosePanelNow(); try { w.Close(); } catch { } }
        State.Drawers.RemoveAll(d => d.Id == data.Id);
        if (State.Drawers.Count == 0) { var fresh = NewData("常用"); State.Drawers.Add(fresh); GetOrCreatePanel(fresh); }
        Save();
        Rail?.Rebuild();
        Tray?.Rebuild();
        ScheduleIconFill();
    }

    public string? BackupTo(string path) { try { return BackupService.Create(State, path); } catch (Exception ex) { Log.Write("backup failed: " + ex.Message); return null; } }

    public bool RestoreFrom(string zipPath)
    {
        var restored = BackupService.Restore(zipPath);
        if (restored == null) return false;
        foreach (var w in _panels.Values) try { w.ClosePanelNow(); w.Close(); } catch { }
        _panels.Clear();
        State = restored;
        App.HoverToOpen = restored.HoverToOpen;
        App.ApplyAccent(restored.AccentColor);
        IconMemory.Clear();
        Rail?.Rebuild();
        Rail?.RefreshAccent();
        Rail?.ApplyAlwaysVisible();
        Tray?.Rebuild();
        ScheduleIconFill();
        return true;
    }

    public void OpenDrawer(DrawerData data) => Rail?.OpenFor(data);
    public void ShowRail() => Rail?.ShowRail();

    public void SetAccent(string hex)
    {
        State.AccentColor = hex; Save(); App.ApplyAccent(hex);
        foreach (var w in _panels.Values) w.RefreshAccent();
        Rail?.RefreshAccent(); Rail?.Pulse();
    }

    public void SetCloseOnLeave(bool on) { State.CloseOnLeave = on; Save(); }
    public void SetRailAlwaysVisible(bool on) { State.RailAlwaysVisible = on; Save(); Rail?.ApplyAlwaysVisible(); }
    public void SetHoverToOpen(bool on) { App.HoverToOpen = State.HoverToOpen = on; Save(); }
    public void SetTopmostAll(bool on) { State.AlwaysOnTop = on; foreach (var w in _panels.Values) w.ApplyTopmost(); Save(); }

    public bool MoveDrawer(DrawerData data, int delta)
    {
        int from = State.Drawers.IndexOf(data), to = from + delta;
        if (from < 0 || to < 0 || to >= State.Drawers.Count) return false;
        State.Drawers.RemoveAt(from);
        State.Drawers.Insert(to, data);
        Save(); Rail?.Rebuild(); Rail?.Reanchor(data); Tray?.Rebuild();
        return true;
    }

    public void ScheduleIconFill()
    {
        var snapshot = State.Drawers.SelectMany(d => d.Items.Select(i => (item: i, i.Path, i.IconCache, d.Id))).ToList();
        if (snapshot.Count == 0) return;

        Task.Run(() =>
        {
            var pending = snapshot.Where(e => string.IsNullOrEmpty(e.IconCache) || !File.Exists(e.IconCache)).ToList();
            if (pending.Count == 0) return;
            int captured = 0;
            foreach (var (item, itemPath, _, drawerId) in pending)
            {
                if (IconSnapshot.Capture(itemPath, drawerId) is not { } png) continue;
                Application.Current?.Dispatcher.Invoke(() => item.IconCache = png);
                captured++;
            }
            if (captured == 0) return;
            Application.Current?.Dispatcher.Invoke(() => { IconMemory.Clear(); Save(); foreach (var w in _panels.Values) w.ReloadIcons(); });
        });
    }

    public void SnapshotAllIcons()
    {
        int captured = 0;
        foreach (var d in State.Drawers)
            foreach (var i in d.Items)
                if ((string.IsNullOrEmpty(i.IconCache) || !File.Exists(i.IconCache)) && IconSnapshot.Capture(i.Path, d.Id) is { } png)
                { i.IconCache = png; captured++; }
        if (captured == 0) return;
        IconMemory.Clear(); Save();
        foreach (var w in _panels.Values) w.ReloadIcons();
    }

    public void RestoreAllToDesktop()
    {
        int restored = 0;
        var stuck = new List<string>();
        foreach (var d in State.Drawers)
        {
            foreach (var item in d.Items.ToArray())
            {
                if (string.IsNullOrEmpty(item.OriginalPath)) continue;
                if (!ItemStore.MoveBack(item)) { stuck.Add(Path.GetFileName(item.Path)); continue; }
                IconSnapshot.Delete(item.IconCache);
                d.Items.Remove(item);
                restored++;
            }
        }
        if (restored > 0) { Save(); foreach (var w in _panels.Values) w.ReloadIcons(); Tray?.Rebuild(); ScheduleIconFill(); }
        if (stuck.Count > 0)
            MessageBox.Show("以下项目无法还原到桌面（文件可能被占用），已保留在抽屉中以免丢失：\n\n" + string.Join("\n", stuck), "Nook", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
