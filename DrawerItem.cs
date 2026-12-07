using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;

namespace Nook;

public sealed class CardMetrics
{
    public double CardWidth { get; init; }
    public double CardHeight { get; init; }
    public double IconSide { get; init; }
    public double IconGap { get; init; }
    public double LabelFont { get; init; }
    public double LabelMaxHeight { get; init; }
    public double LineHeight { get; init; }
    public double Radius { get; init; }
    public double LabelMargin { get; init; }
    public double PlusSide { get; init; }

    public Thickness IconTopMargin => new(0, (CardHeight - IconSide - IconGap - LabelMaxHeight) / 2, 0, 0);
    public Thickness IconMargin => new(0, 0, 0, IconGap);
    public Thickness LabelPadding => new(LabelMargin, 0, LabelMargin, 0);

    public static CardMetrics For(string? size) => size switch
    {
        "small" => new() { CardWidth = 80, CardHeight = 82, IconSide = 30, IconGap = 5, LabelFont = 9, LabelMaxHeight = 24, LineHeight = 11, Radius = 11, LabelMargin = 4, PlusSide = 13 },
        "large" => new() { CardWidth = 112, CardHeight = 128, IconSide = 58, IconGap = 9, LabelFont = 11.5, LabelMaxHeight = 34, LineHeight = 16, Radius = 16, LabelMargin = 9, PlusSide = 21 },
        _ => new() { CardWidth = 90, CardHeight = 102, IconSide = 40, IconGap = 7, LabelFont = 10, LabelMaxHeight = 29, LineHeight = 13.5, Radius = 13, LabelMargin = 4, PlusSide = 17 }
    };
}

public sealed class DrawerItem : INotifyPropertyChanged
{
    private static readonly ConcurrentDictionary<string, string> ShellNames = new(StringComparer.OrdinalIgnoreCase);
    private string _name;
    private ImageSource? _icon;
    private bool _isSelected, _isMissing;
    private CardMetrics _metrics;

    public DrawerItem(string path, bool isAddTile = false, string? iconCache = null, CardMetrics? metrics = null, string? originalPath = null)
    {
        Path = path; OriginalPath = originalPath; IsAddTile = isAddTile; IconCachePath = iconCache;
        _metrics = metrics ?? CardMetrics.For(null);
        if (isAddTile) { _name = "添加"; return; }
        if (ShellItem.IsShellPath(path)) { _name = ShellNames.TryGetValue(path, out var c) ? c : "系统对象"; return; }

        string n = System.IO.Path.GetFileName(path.TrimEnd(System.IO.Path.DirectorySeparatorChar));
        if (string.IsNullOrEmpty(n)) n = path;
        for (int i = 0; i < 3; i++)
        {
            string ext = System.IO.Path.GetExtension(n);
            if (n.Length <= ext.Length || ext.ToLowerInvariant() is not (".lnk" or ".url" or ".exe")) break;
            n = System.IO.Path.GetFileNameWithoutExtension(n);
        }
        _name = n;
    }

    public string Path { get; }
    public string? OriginalPath { get; }
    public bool IsAddTile { get; }
    public string? IconCachePath { get; }

    public string Name
    {
        get => _name;
        set { if (_name != value) { _name = value; Notify(nameof(Name)); Notify(nameof(FullTip)); } }
    }

    public string FullTip => IsAddTile ? "添加程序或文件到此抽屉"
        : ShellItem.IsShellPath(Path) ? _name
        : $"{_name}\n{(string.IsNullOrEmpty(OriginalPath) ? Path : OriginalPath)}";

    public static string? ResolveAndCacheShellName(string shellPath) =>
        ShellNames.TryGetValue(shellPath, out var c) ? c
        : (ShellItem.GetDisplayName(shellPath) is { Length: > 0 } r ? ShellNames[shellPath] = r : null);

    public CardMetrics Metrics => _metrics;
    public void MetricsOverride(CardMetrics m) { _metrics = m; Notify(nameof(Metrics)); }

    public bool IsMissing { get => _isMissing; set { if (_isMissing != value) { _isMissing = value; Notify(nameof(IsMissing)); } } }
    public ImageSource? Icon { get => _icon; set { if (!ReferenceEquals(_icon, value)) { _icon = value; Notify(nameof(Icon)); } } }
    public bool IsSelected { get => _isSelected; set { if (_isSelected != value) { _isSelected = value; Notify(nameof(IsSelected)); } } }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}
