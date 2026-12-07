using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace Nook;

public sealed class DesktopCandidate : INotifyPropertyChanged
{
    private bool _selected = true;
    public string FullPath { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Category { get; init; } = "其他";
    public bool IsShortcut { get; init; }
    public bool Selected { get => _selected; set { if (_selected != value) { _selected = value; PropertyChanged?.Invoke(this, new(nameof(Selected))); } } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class ImportWindow : Window
{
    private readonly DrawerManager _manager;
    private readonly ObservableCollection<DesktopCandidate> _candidates = new();
    private bool _busy;

    public ImportWindow(DrawerManager manager, DrawerData? preferred = null)
    {
        InitializeComponent();
        _manager = manager;
        ListHost.ItemsSource = _candidates;
        foreach (var d in _manager.State.Drawers) DrawerPicker.Items.Add(d.Name);
        DrawerPicker.SelectedIndex = preferred != null && _manager.State.Drawers.IndexOf(preferred) is int idx and >= 0 ? idx : (DrawerPicker.Items.Count > 0 ? 0 : -1);
        ScanDesktop();
    }

    private void ScanDesktop()
    {
        _candidates.Clear();
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!Directory.Exists(desktop)) { SummaryText.Text = "未找到桌面目录"; UpdateBtn(); return; }

        var tracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in _manager.State.Drawers.SelectMany(d => d.Items))
        {
            if (!string.IsNullOrEmpty(it.Path)) tracked.Add(it.Path);
            if (!string.IsNullOrEmpty(it.OriginalPath)) tracked.Add(it.OriginalPath);
        }

        var list = new List<DesktopCandidate>();
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(desktop))
            {
                string name = Path.GetFileName(entry);
                if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || tracked.Contains(entry)) continue;
                try { if ((File.GetAttributes(entry) & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue; } catch { continue; }

                bool isDir = Directory.Exists(entry);
                string ext = isDir ? "" : Path.GetExtension(entry).ToLowerInvariant();
                string display = isDir ? name : (ext is ".lnk" or ".url" or ".exe" ? Path.GetFileNameWithoutExtension(name) : name);
                list.Add(new DesktopCandidate
                {
                    FullPath = entry, DisplayName = string.IsNullOrEmpty(display) ? name : display,
                    Category = Classify(entry, isDir, ext), IsShortcut = !isDir && ext is ".lnk" or ".url" or ".appref-ms"
                });
            }
        }
        catch (Exception ex) { Log.Write("desktop scan failed: " + ex.Message); }

        foreach (var c in list.OrderBy(x => x.Category).ThenBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase)) _candidates.Add(c);
        SummaryText.Text = _candidates.Count == 0 ? "当前用户桌面已经很干净，没有可收纳的项目" : $"共发现 {_candidates.Count} 项（已跳过系统/隐藏文件与已收纳项目）";
        UpdateBtn();
    }

    private static string Classify(string path, bool isDir, string ext)
    {
        if (isDir) return "文件夹";
        if (ext == ".url") return IsGameUrl(path) ? "游戏" : "应用";
        return ext switch
        {
            ".lnk" or ".exe" or ".bat" or ".cmd" or ".appref-ms" => "应用",
            ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt" or ".md" or ".csv" or ".json" or ".xml" or ".zip" or ".rar" or ".7z" or ".tar" or ".gz" => "文档",
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg" or ".mp4" or ".mkv" or ".avi" or ".mov" or ".mp3" or ".wav" or ".flac" => "媒体",
            _ => "其他"
        };
    }

    private static bool IsGameUrl(string urlFile)
    {
        try
        {
            return File.ReadLines(urlFile).Where(l => l.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))
                .Select(l => l[4..]).Any(u => u.StartsWith("steam://", StringComparison.OrdinalIgnoreCase)
                    || u.StartsWith("com.epicgames.launcher://", StringComparison.OrdinalIgnoreCase)
                    || u.StartsWith("uplay://", StringComparison.OrdinalIgnoreCase)
                    || u.StartsWith("battlenet://", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    private void UpdateBtn() { int n = _candidates.Count(c => c.Selected); ImportBtn.Content = n > 0 ? $"开始收纳 ({n} 项)" : "开始收纳"; ImportBtn.IsEnabled = !_busy && n > 0; }
    private void Mode_Changed(object sender, RoutedEventArgs e) { if (DrawerPicker != null && ModeSingle != null) DrawerPicker.IsEnabled = ModeSingle.IsChecked == true; }
    private void SelectAll_Click(object sender, RoutedEventArgs e) { foreach (var c in _candidates) c.Selected = true; UpdateBtn(); }
    private void SelectNone_Click(object sender, RoutedEventArgs e) { foreach (var c in _candidates) c.Selected = false; UpdateBtn(); }
    private void SelectShortcuts_Click(object sender, RoutedEventArgs e) { foreach (var c in _candidates) c.Selected = c.IsShortcut; UpdateBtn(); }
    private void ItemCheck_Click(object sender, RoutedEventArgs e) => UpdateBtn();

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var chosen = _candidates.Where(c => c.Selected).ToList();
        if (chosen.Count == 0 || _busy) return;
        _busy = true; ImportBtn.IsEnabled = false;
        StatusText.Text = $"正在收纳 {chosen.Count} 项并抓取图标快照…";

        bool auto = ModeAuto.IsChecked == true;
        int idx = DrawerPicker.SelectedIndex;
        var single = idx >= 0 && idx < _manager.State.Drawers.Count ? _manager.State.Drawers[idx] : _manager.State.Drawers.First();
        var plan = chosen.Select(c => (c, drawer: auto ? _manager.GetOrCreateDrawerByName(c.Category) : single)).ToList();

        var (added, stuck) = await Task.Run(() =>
        {
            var ok = new List<(DrawerData d, ItemData it)>();
            var fail = new List<string>();
            foreach (var (cand, drawer) in plan)
            {
                string p = cand.FullPath;
                if (!File.Exists(p) && !Directory.Exists(p)) continue;
                var entry = new ItemData { Path = p, IconCache = IconSnapshot.Capture(p, drawer.Id) };
                if (ItemStore.TryMoveIn(p, drawer.Id, out string stored)) { entry.OriginalPath = p; entry.Path = stored; ok.Add((drawer, entry)); }
                else { IconSnapshot.Delete(entry.IconCache); fail.Add(cand.DisplayName); }
            }
            return (ok, fail);
        });

        foreach (var (d, it) in added)
            if (!d.Items.Any(i => string.Equals(i.Path, it.Path, StringComparison.OrdinalIgnoreCase))) d.Items.Add(it);

        _manager.CommitBatchImport();
        _busy = false;

        if (stuck.Count > 0)
            MessageBox.Show(this, $"已成功收纳 {added.Count} 项。\n\n以下 {stuck.Count} 项未能移动（被占用/超300MB/权限不足），已保留在桌面：\n{string.Join("\n", stuck.Take(12))}{(stuck.Count > 12 ? "\n…" : "")}", "Nook", MessageBoxButton.OK, MessageBoxImage.Information);
        else _manager.Tray?.Say($"已从桌面批量收纳 {added.Count} 项，移到屏幕顶边即可打开抽屉。");
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e) { if (!_busy) Close(); }
    private void TitleDrag(object sender, MouseButtonEventArgs e) { if (e.ClickCount == 1) DragMove(); }
}
