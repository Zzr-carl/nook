using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace Nook
{
    public sealed class DrawerManager
    {
        private readonly Dictionary<string, DrawerWindow> _panels = new();

        public AppState State { get; private set; } = new();

        public TrayHost? Tray { get; set; }

        public RailWindow? Rail { get; private set; }

        public IEnumerable<DrawerWindow> Panels => _panels.Values;

        public void Start()
        {
            var c = System.Diagnostics.Stopwatch.StartNew();
            State = Store.Load();
            Log.Write($"boot: 读配置 {c.ElapsedMilliseconds}ms");
            App.HoverToOpen = State.HoverToOpen;
            App.ApplyAccent(State.AccentColor);

            if (State.Drawers.Count == 0)
            {
                State.Drawers.Add(NewData("常用"));
                Store.Save(State);
            }

            Rail = new RailWindow(this);
            Log.Write($"boot: 轨道构造 {c.ElapsedMilliseconds}ms");
            Rail.Show();
            Log.Write($"boot: 轨道显示 {c.ElapsedMilliseconds}ms");

            Tray?.Rebuild();
            Log.Write($"boot: 托盘菜单 {c.ElapsedMilliseconds}ms");

            // 缺的图标快照在后台补齐，别等用户第一次展开时才去问 shell
            ScheduleIconFill();
            Log.Write($"boot: 启动完成 {c.ElapsedMilliseconds}ms");
        }

        /// <summary>刚被挪去别的抽屉的条目，源面板的"拖出即移除"要跳过它。</summary>
        private readonly Dictionary<string, DateTime> _justMoved = new(StringComparer.OrdinalIgnoreCase);

        public bool WasMovedToAnotherDrawer(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;

            foreach (var (key, at) in _justMoved.ToArray())
                if ((DateTime.Now - at).TotalSeconds > 5) _justMoved.Remove(key);

            return _justMoved.ContainsKey(path);
        }

        /// <summary>把一个条目从源抽屉挪到目标抽屉。文件本身不动，只改归属。</summary>
        public void MoveItemToDrawer(string sourceId, string path, string targetId) =>
            MoveItemsToDrawer(sourceId, new[] { path }, targetId);

        /// <summary>批量把多个条目从源抽屉挪到目标抽屉。文件本身不动，只改归属。</summary>
        public void MoveItemsToDrawer(string sourceId, IEnumerable<string> paths, string targetId)
        {
            if (sourceId == targetId) return;

            var source = State.Drawers.FirstOrDefault(d => d.Id == sourceId);
            var target = State.Drawers.FirstOrDefault(d => d.Id == targetId);
            if (source == null || target == null) return;

            int moved = 0;
            foreach (string path in paths)
            {
                if (string.IsNullOrEmpty(path)) continue;

                var item = source.Items.FirstOrDefault(
                    i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase));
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

            Log.Write($"moved {moved} item(s) to drawer: {source.Name} → {target.Name}");
        }

        public bool IsDrawerExpanded(string drawerId) =>
            _panels.TryGetValue(drawerId, out var panel) && panel.IsExpanded;

        public void CloseAllExpandedPanels()
        {
            foreach (var panel in _panels.Values)
            {
                if (panel.IsExpanded) panel.ClosePanelNow();
            }
        }

        public void Dispose()
        {
            Rail?.Cleanup();
        }

        public void Save() => Store.Save(State);

        private static DrawerData NewData(string name) => new()
        {
            Name = name,
            Width = 680,
            Height = 500
        };

        /// <summary>面板按需创建，避免九个窗口常驻内存。</summary>
        public DrawerWindow GetOrCreatePanel(DrawerData data)
        {
            if (_panels.TryGetValue(data.Id, out var existing)) return existing;

            var window = new DrawerWindow(data, this);
            _panels[data.Id] = window;
            window.InitializePanel();

            return window;
        }

        public void CreateDrawer()
        {
            var data = NewData($"抽屉 {State.Drawers.Count + 1}");
            State.Drawers.Add(data);
            Save();

            Rail?.Rebuild();
            Rail?.ShowRail();
            Tray?.Rebuild();

            _ = System.Threading.Tasks.Task.Delay(240)
                .ContinueWith(_ => Application.Current.Dispatcher.Invoke(() => OpenDrawer(data)));
        }

        public DrawerData GetOrCreateDrawerByName(string name)
        {
            var existing = State.Drawers.FirstOrDefault(
                d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return existing;

            var created = NewData(name);
            State.Drawers.Add(created);
            return created;
        }

        public void CommitBatchImport()
        {
            // 若默认的空「常用」抽屉没装任何东西且已有其它新分类抽屉，自动清掉避免空占位
            if (State.Drawers.Count > 1)
            {
                State.Drawers.RemoveAll(d => d.Name == "常用" && d.Items.Count == 0 && !_panels.ContainsKey(d.Id));
            }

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
                if (!ItemStore.MoveBack(item))
                {
                    stuck.Add(System.IO.Path.GetFileName(item.Path));
                    continue;
                }

                IconSnapshot.Delete(item.IconCache);
                data.Items.Remove(item);
            }

            if (stuck.Count > 0)
            {
                Save();
                if (_panels.TryGetValue(data.Id, out var existing)) existing.ReloadIcons();
                Tray?.Rebuild();

                MessageBox.Show(
                    $"抽屉「{data.Name}」中以下项目无法还原回原位置（可能正在使用或被占用），已保留在此抽屉中以免文件丢失：\n\n"
                    + string.Join("\n", stuck)
                    + "\n\n请关闭占用程序后再删除抽屉。",
                    "Nook", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (_panels.TryGetValue(data.Id, out var window))
            {
                window.ClosePanelNow();
                _panels.Remove(data.Id);
                try { window.Close(); } catch { }
            }

            State.Drawers.RemoveAll(d => d.Id == data.Id);

            if (State.Drawers.Count == 0)
            {
                var fresh = NewData("常用");
                State.Drawers.Add(fresh);
                GetOrCreatePanel(fresh);
            }

            Save();
            Rail?.Rebuild();
            Tray?.Rebuild();

            // 缺的图标快照在后台补齐，别等用户第一次展开时才去问 shell
            ScheduleIconFill();
        }

        public string? BackupTo(string path)
        {
            try { return BackupService.Create(State, path); }
            catch (Exception ex) { Log.Write("backup failed: " + ex.Message); return null; }
        }

        public bool RestoreFrom(string zipPath)
        {
            var restored = BackupService.Restore(zipPath);
            if (restored == null) return false;

            Reload(restored);
            return true;
        }

        private void Reload(AppState state)
        {
            foreach (var w in _panels.Values)
            {
                try { w.ClosePanelNow(); w.Close(); } catch { }
            }

            _panels.Clear();
            State = state;
            App.HoverToOpen = state.HoverToOpen;
            App.ApplyAccent(state.AccentColor);
            IconMemory.Clear();

            Rail?.Rebuild();
            Rail?.RefreshAccent();
            Rail?.ApplyAlwaysVisible();
            Tray?.Rebuild();

            // 缺的图标快照在后台补齐，别等用户第一次展开时才去问 shell
            ScheduleIconFill();
        }

        public void OpenDrawer(DrawerData data) => Rail?.OpenFor(data);

        public void ShowRail() => Rail?.ShowRail();

        public void CloseAllPanels() => Rail?.CloseOpenPanel();

        /// <summary>换主题色：写配置、刷新全局资源、所有已建面板和轨立即跟随。</summary>
        public void SetAccent(string hex)
        {
            State.AccentColor = hex;
            Save();
            App.ApplyAccent(hex);

            foreach (var w in _panels.Values) w.RefreshAccent();
            Rail?.RefreshAccent();
            Rail?.Pulse();   // 闪一下新颜色，别让用户对着空气猜
        }

        public void SetCloseOnLeave(bool on)
        {
            State.CloseOnLeave = on;
            Save();
        }

        public void SetRailAlwaysVisible(bool on)
        {
            State.RailAlwaysVisible = on;
            Save();
            Rail?.ApplyAlwaysVisible();
        }

        public void SetHoverToOpen(bool on)
        {
            App.HoverToOpen = on;
            State.HoverToOpen = on;
            Save();
        }

        public void SetTopmostAll(bool on)
        {
            State.AlwaysOnTop = on;
            foreach (var w in _panels.Values) w.ApplyTopmost();
            Save();
        }

        /// <summary>启动后补抓缺的图标快照：把 shell 查询从"每次展开"挪到"开机一次"。</summary>
        /// <summary>在轨道上挪动一个抽屉。delta 为 -1 左移、+1 右移。</summary>
        public bool MoveDrawer(DrawerData data, int delta)
        {
            int from = State.Drawers.IndexOf(data);
            int to = from + delta;

            if (from < 0 || to < 0 || to >= State.Drawers.Count) return false;

            State.Drawers.RemoveAt(from);
            State.Drawers.Insert(to, data);
            Save();

            Rail?.Rebuild();
            Rail?.Reanchor(data);
            Tray?.Rebuild();

            Log.Write($"drawer moved: {data.Name} {from} -> {to}");
            return true;
        }

        public void ScheduleIconFill()
        {
            // 先在调用线程拍一份快照，避免后台线程直接遍历 UI 线程正在改动的 List
            var snapshot = new List<(ItemData item, string itemPath, string? iconCache, string drawerId)>();

            foreach (var drawer in State.Drawers)
                foreach (var item in drawer.Items)
                    snapshot.Add((item, item.Path, item.IconCache, drawer.Id));

            if (snapshot.Count == 0) return;

            Task.Run(() =>
            {
                var pending = new List<(ItemData item, string itemPath, string drawerId)>();

                foreach (var entry in snapshot)
                {
                    if (string.IsNullOrEmpty(entry.iconCache) || !System.IO.File.Exists(entry.iconCache))
                        pending.Add((entry.item, entry.itemPath, entry.drawerId));
                }

                if (pending.Count == 0) return;

                var clock = System.Diagnostics.Stopwatch.StartNew();
                int captured = 0;

                foreach (var (item, itemPath, drawerId) in pending)
                {
                    string? png = IconSnapshot.Capture(itemPath, drawerId);
                    if (png == null) continue;

                    var target = item;
                    string path = png;
                    Application.Current?.Dispatcher.Invoke(() => target.IconCache = path);
                    captured++;
                }

                if (captured == 0) return;

                Application.Current?.Dispatcher.Invoke(() =>
                {
                    IconMemory.Clear();
                    Save();
                    foreach (var w in _panels.Values) w.ReloadIcons();
                });

                Log.Write($"icon fill: {captured}/{pending.Count} 用时 {clock.ElapsedMilliseconds}ms");
            });
        }

        public void SnapshotAllIcons()
        {
            int captured = 0;

            foreach (var drawer in State.Drawers)
            {
                foreach (var item in drawer.Items)
                {
                    if (!string.IsNullOrEmpty(item.IconCache) && System.IO.File.Exists(item.IconCache)) continue;

                    string? png = IconSnapshot.Capture(item.Path, drawer.Id);
                    if (png != null)
                    {
                        item.IconCache = png;
                        captured++;
                    }
                }
            }

            if (captured == 0) return;

            Log.Write($"icon snapshot (all): {captured}");
            IconMemory.Clear();
            Save();
            foreach (var w in _panels.Values) w.ReloadIcons();
        }

        public void RestoreAllToDesktop()
        {
            int restored = 0;
            var stuck = new List<string>();

            foreach (var drawer in State.Drawers)
            {
                foreach (var item in drawer.Items.ToArray())
                {
                    if (string.IsNullOrEmpty(item.OriginalPath)) continue;

                    if (!ItemStore.MoveBack(item))
                    {
                        stuck.Add(System.IO.Path.GetFileName(item.Path));
                        continue;
                    }

                    IconSnapshot.Delete(item.IconCache);
                    drawer.Items.Remove(item);
                    restored++;
                }
            }

            if (restored > 0)
            {
                Log.Write($"restore all (global): {restored}");
                Save();

                foreach (var w in _panels.Values) w.ReloadIcons();
                Tray?.Rebuild();

                // 缺的图标快照在后台补齐，别等用户第一次展开时才去问 shell
                ScheduleIconFill();
            }

            if (stuck.Count > 0)
            {
                MessageBox.Show(
                    "以下项目无法还原到桌面（文件可能正在使用或被占用），已继续保留在抽屉中以免丢失：\n\n"
                    + string.Join("\n", stuck),
                    "Nook", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}
