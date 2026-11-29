using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace Nook
{
    public sealed class DesktopCandidate : INotifyPropertyChanged
    {
        private bool _selected = true;

        public string FullPath { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public string Category { get; init; } = "其他";
        public bool IsShortcut { get; init; }

        public bool Selected
        {
            get => _selected;
            set
            {
                if (_selected == value) return;
                _selected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>扫描当前用户桌面并一键按分类（或指定抽屉）批量收纳。</summary>
    public partial class ImportWindow : Window
    {
        private readonly DrawerManager _manager;
        private readonly DrawerData? _preferred;
        private readonly ObservableCollection<DesktopCandidate> _candidates = new();
        private bool _busy;

        public ImportWindow(DrawerManager manager, DrawerData? preferredDrawer = null)
        {
            InitializeComponent();
            _manager = manager;
            _preferred = preferredDrawer;

            ListHost.ItemsSource = _candidates;

            foreach (var drawer in _manager.State.Drawers)
                DrawerPicker.Items.Add(drawer.Name);

            if (_preferred != null)
            {
                int idx = _manager.State.Drawers.IndexOf(_preferred);
                if (idx >= 0) DrawerPicker.SelectedIndex = idx;
            }
            else if (DrawerPicker.Items.Count > 0)
            {
                DrawerPicker.SelectedIndex = 0;
            }

            ScanDesktop();
        }

        private void ScanDesktop()
        {
            _candidates.Clear();

            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!Directory.Exists(desktop))
            {
                SummaryText.Text = "未找到桌面目录";
                UpdateImportButton();
                return;
            }

            var tracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in _manager.State.Drawers)
            {
                foreach (var it in d.Items)
                {
                    if (!string.IsNullOrEmpty(it.Path)) tracked.Add(it.Path);
                    if (!string.IsNullOrEmpty(it.OriginalPath)) tracked.Add(it.OriginalPath);
                }
            }

            var entries = new List<DesktopCandidate>();

            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(desktop))
                {
                    string name = Path.GetFileName(entry);
                    if (string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                    if (tracked.Contains(entry)) continue;

                    try
                    {
                        var attrs = File.GetAttributes(entry);
                        if ((attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                    }
                    catch { continue; }

                    bool isDir = Directory.Exists(entry);
                    string ext = isDir ? "" : Path.GetExtension(entry).ToLowerInvariant();
                    string category = Classify(entry, isDir, ext);
                    bool isShortcut = !isDir && ext is ".lnk" or ".url" or ".appref-ms";

                    string display = isDir
                        ? name
                        : (ext is ".lnk" or ".url" or ".exe" ? Path.GetFileNameWithoutExtension(name) : name);

                    entries.Add(new DesktopCandidate
                    {
                        FullPath = entry,
                        DisplayName = string.IsNullOrEmpty(display) ? name : display,
                        Category = category,
                        IsShortcut = isShortcut,
                        Selected = true
                    });
                }
            }
            catch (Exception ex)
            {
                Log.Write("desktop scan failed: " + ex.Message);
            }

            foreach (var c in entries.OrderBy(x => x.Category).ThenBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase))
                _candidates.Add(c);

            SummaryText.Text = _candidates.Count == 0
                ? "当前用户桌面已经很干净，没有可收纳的项目"
                : $"共发现 {_candidates.Count} 项（已跳过系统/隐藏文件与已收纳项目）";

            UpdateImportButton();
        }

        private static string Classify(string path, bool isDir, string ext)
        {
            if (isDir) return "文件夹";

            if (ext == ".url")
            {
                if (IsGameUrl(path)) return "游戏";
                return "应用";
            }

            return ext switch
            {
                ".lnk" or ".exe" or ".bat" or ".cmd" or ".appref-ms" => "应用",
                ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx"
                    or ".txt" or ".md" or ".csv" or ".json" or ".xml"
                    or ".zip" or ".rar" or ".7z" or ".tar" or ".gz" => "文档",
                ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg"
                    or ".mp4" or ".mkv" or ".avi" or ".mov" or ".mp3" or ".wav" or ".flac" => "媒体",
                _ => "其他"
            };
        }

        private static bool IsGameUrl(string urlFile)
        {
            try
            {
                foreach (string line in File.ReadLines(urlFile))
                {
                    if (!line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase)) continue;
                    string u = line.Substring(4);
                    return u.StartsWith("steam://", StringComparison.OrdinalIgnoreCase)
                        || u.StartsWith("com.epicgames.launcher://", StringComparison.OrdinalIgnoreCase)
                        || u.StartsWith("uplay://", StringComparison.OrdinalIgnoreCase)
                        || u.StartsWith("battlenet://", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { }
            return false;
        }

        private void UpdateImportButton()
        {
            int count = _candidates.Count(c => c.Selected);
            ImportBtn.Content = count > 0 ? $"开始收纳 ({count} 项)" : "开始收纳";
            ImportBtn.IsEnabled = !_busy && count > 0;
        }

        private void Mode_Changed(object sender, RoutedEventArgs e)
        {
            if (DrawerPicker != null && ModeSingle != null)
                DrawerPicker.IsEnabled = ModeSingle.IsChecked == true;
        }

        private void SelectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var c in _candidates) c.Selected = true;
            UpdateImportButton();
        }

        private void SelectNone_Click(object sender, RoutedEventArgs e)
        {
            foreach (var c in _candidates) c.Selected = false;
            UpdateImportButton();
        }

        private void SelectShortcuts_Click(object sender, RoutedEventArgs e)
        {
            foreach (var c in _candidates) c.Selected = c.IsShortcut;
            UpdateImportButton();
        }

        private void ItemCheck_Click(object sender, RoutedEventArgs e) => UpdateImportButton();

        private async void Import_Click(object sender, RoutedEventArgs e)
        {
            var chosen = _candidates.Where(c => c.Selected).ToList();
            if (chosen.Count == 0 || _busy) return;

            bool autoCategory = ModeAuto.IsChecked == true;
            int selectedDrawerIdx = DrawerPicker.SelectedIndex;

            _busy = true;
            ImportBtn.IsEnabled = false;
            StatusText.Text = $"正在收纳 {chosen.Count} 项并抓取图标快照…";

            // 先在 UI 线程决定每个目标抽屉
            var plan = new List<(DesktopCandidate item, DrawerData drawer)>(chosen.Count);
            if (autoCategory)
            {
                foreach (var c in chosen)
                {
                    var drawer = _manager.GetOrCreateDrawerByName(c.Category);
                    plan.Add((c, drawer));
                }
            }
            else
            {
                var drawer = (selectedDrawerIdx >= 0 && selectedDrawerIdx < _manager.State.Drawers.Count)
                    ? _manager.State.Drawers[selectedDrawerIdx]
                    : _manager.State.Drawers.First();
                foreach (var c in chosen)
                    plan.Add((c, drawer));
            }

            // 磁盘移动与图标抓取放到后台，避免 90 个图标卡住窗口
            var result = await Task.Run(() =>
            {
                var added = new List<(DrawerData drawer, ItemData entry)>();
                var stuck = new List<string>();

                foreach (var (cand, drawer) in plan)
                {
                    string path = cand.FullPath;
                    if (!File.Exists(path) && !Directory.Exists(path)) continue;

                    var entry = new ItemData { Path = path };
                    entry.IconCache = IconSnapshot.Capture(path, drawer.Id);

                    if (ItemStore.TryMoveIn(path, drawer.Id, out string stored))
                    {
                        entry.OriginalPath = path;
                        entry.Path = stored;
                        added.Add((drawer, entry));
                    }
                    else
                    {
                        IconSnapshot.Delete(entry.IconCache);
                        stuck.Add(cand.DisplayName);
                    }
                }

                return (added, stuck);
            });

            foreach (var (drawer, entry) in result.added)
            {
                if (!drawer.Items.Any(i => string.Equals(i.Path, entry.Path, StringComparison.OrdinalIgnoreCase)))
                    drawer.Items.Add(entry);
            }

            _manager.CommitBatchImport();

            _busy = false;
            Log.Write($"batch import: ok={result.added.Count}, stuck={result.stuck.Count}");

            if (result.stuck.Count > 0)
            {
                MessageBox.Show(this,
                    $"已成功收纳 {result.added.Count} 项。\n\n"
                    + $"以下 {result.stuck.Count} 项未能移动（可能正在使用、超过 300MB 或权限不足），已保留在桌面：\n"
                    + string.Join("\n", result.stuck.Take(12))
                    + (result.stuck.Count > 12 ? "\n…" : ""),
                    "Nook", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                _manager.Tray?.Say($"已从桌面批量收纳 {result.added.Count} 项，移到屏幕顶边即可打开抽屉。");
            }

            Close();
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            if (!_busy) Close();
        }

        private void TitleDrag(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 1) DragMove();
        }
    }
}
