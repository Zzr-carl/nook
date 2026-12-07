using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace Nook;

public partial class AccentWindow : Window
{
    private static readonly string[] Presets = { "#E9B872", "#E8836F", "#F0A35E", "#9CCB86", "#6FC2B0", "#7FA8D9", "#A99BD6", "#D98CA6", "#C9CCD1" };
    private readonly DrawerManager _manager;

    public AccentWindow(DrawerManager manager)
    {
        InitializeComponent();
        _manager = manager;
        HexBox.Text = Normalize(manager.State.AccentColor);
        RenderPresets();
        Preview.Background = new SolidColorBrush(App.AccentColor);
    }

    private void RenderPresets()
    {
        Swatches.Children.Clear();
        string current = Normalize(_manager.State.AccentColor);
        foreach (string hex in Presets)
        {
            bool sel = string.Equals(Normalize(hex), current, StringComparison.OrdinalIgnoreCase);
            var chip = new Border
            {
                CornerRadius = new(8), Background = new SolidColorBrush(ParseHex(hex, App.AccentColor)),
                Margin = new(4), Height = 34, Cursor = Cursors.Hand, ToolTip = hex,
                BorderThickness = new(sel ? 2 : 1),
                BorderBrush = new SolidColorBrush(sel ? Colors.White : Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF))
            };
            chip.MouseLeftButtonDown += (_, _) => ApplyHex(hex);
            Swatches.Children.Add(chip);
        }
    }

    private void ApplyHex(string hex)
    {
        var c = ParseHex(hex, Colors.Transparent);
        if (c == Colors.Transparent && hex != "#000000") { Hint.Text = "这个颜色代码认不出来，试试 #RRGGBB"; return; }
        string norm = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        _manager.SetAccent(norm);
        HexBox.Text = norm;
        Hint.Text = "已生效：刻度、强调条、边框都换好了";
        Preview.Background = new SolidColorBrush(App.AccentColor);
        RenderPresets();
    }

    private void ApplyHex_Click(object sender, RoutedEventArgs e) => ApplyHex(HexBox.Text.Trim());
    private void HexBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) ApplyHex(HexBox.Text.Trim()); }

    private void HexBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (HexBox == null || Preview == null) return;
        string t = HexBox.Text.Trim();
        if (t.Length == 7 && t.StartsWith('#') && ParseHex(t, Colors.Transparent) is var c && c != Colors.Transparent)
            Preview.Background = new SolidColorBrush(c);
    }

    private void Picker_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new WinForms.ColorDialog { FullOpen = true, Color = Drawing.Color.FromArgb(App.AccentColor.A, App.AccentColor.R, App.AccentColor.G, App.AccentColor.B) };
        if (dlg.ShowDialog() == WinForms.DialogResult.OK) ApplyHex($"#{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}");
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void TitleDrag(object sender, MouseButtonEventArgs e) { if (e.ClickCount == 1) DragMove(); }
    private static string Normalize(string hex) => ParseHex(hex, Colors.Transparent) is var c && c != Colors.Transparent ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : hex.Trim();
    private static Color ParseHex(string hex, Color fb) { try { return (Color)ColorConverter.ConvertFromString(hex.Trim()); } catch { return fb; } }
}
