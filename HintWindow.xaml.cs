using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Nook;

public partial class HintWindow : Window
{
    private const int MaxIcons = 6;
    private int _version;

    public HintWindow() => InitializeComponent();

    public void ShowForPx(DrawerData data, double tickCenterXPx, int topPx, MonitorMetrics mon)
    {
        try
        {
            int ver = ++_version;
            NameText.Text = data.Name;
            CountText.Text = $"{data.Items.Count} 项";
            Icons.Children.Clear();

            int shown = 0;
            var pending = new List<(string key, string? cache)>();
            foreach (var item in data.Items)
            {
                if (shown + pending.Count >= MaxIcons) break;
                string key = IconMemory.KeyFor(item.IconCache, item.Path);
                if (IconMemory.Get(key) is { } src) { Icons.Children.Add(MakeIcon(src)); shown++; }
                else if (!string.IsNullOrEmpty(item.IconCache)) pending.Add((key, item.IconCache));
            }

            Icons.Visibility = shown == 0 ? Visibility.Collapsed : Visibility.Visible;
            PositionAndShowPx(tickCenterXPx, topPx, mon);

            if (pending.Count == 0) return;
            _ = Task.Run(() =>
            {
                var loaded = new List<ImageSource>(pending.Count);
                foreach (var (key, cache) in pending)
                    if (IconSnapshot.Load(cache, 64) is { } img) { IconMemory.Put(key, img); loaded.Add(img); }
                if (loaded.Count == 0) return;

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (ver != _version || !IsVisible) return;
                    foreach (var img in loaded) { if (Icons.Children.Count >= MaxIcons) break; Icons.Children.Add(MakeIcon(img)); }
                    if (Icons.Children.Count > 0) { Icons.Visibility = Visibility.Visible; PositionAndShowPx(tickCenterXPx, topPx, mon); }
                }));
            });
        }
        catch (Exception ex) { Log.Write("hint FAILED: " + ex.Message); }
    }

    private static Image MakeIcon(ImageSource src) => new() { Source = src, Width = 22, Height = 22, Stretch = Stretch.Uniform, Margin = new(0, 0, 7, 0) };

    private void PositionAndShowPx(double tickCenterXPx, int topPx, MonitorMetrics mon)
    {
        Opacity = 0;
        if (!IsVisible) Show();
        UpdateLayout();
        double wPx = ActualWidth * mon.ScaleX, pad = 6 * mon.ScaleX;
        int lx = (int)Math.Round(Math.Clamp(tickCenterXPx - wPx / 2.0, mon.WorkPx.Left + pad, Math.Max(mon.WorkPx.Left + pad, mon.WorkPx.Right - pad - wPx)));
        MonitorHelper.PlaceWindowPx(this, lx, topPx, ActualWidth, ActualHeight, mon);
        Opacity = 1;
    }

    public void HideHint() { _version++; if (IsVisible) Hide(); }
}
