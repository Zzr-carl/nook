using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Nook
{
    /// <summary>悬停刻度时的小预览卡：名字、条目数、前几个图标。不抢焦点。</summary>
    public partial class HintWindow : Window
    {
        private const int MaxIcons = 6;
        private const double IconSide = 22;
        private int _version;

        public HintWindow()
        {
            InitializeComponent();
        }

        public void ShowFor(DrawerData data, double tickCenterX, double top, Rect workDip)
        {
            try
            {
                int version = ++_version;
                NameText.Text = data.Name;
                CountText.Text = $"{data.Items.Count} 项";

                Icons.Children.Clear();

                int shown = 0;
                var pending = new List<(string key, string? cachePath)>();

                foreach (var item in data.Items)
                {
                    if (shown + pending.Count >= MaxIcons) break;

                    string key = IconMemory.KeyFor(item.IconCache, item.Path);
                    var src = IconMemory.Get(key);
                    if (src != null)
                    {
                        Icons.Children.Add(MakeIcon(src));
                        shown++;
                    }
                    else if (!string.IsNullOrEmpty(item.IconCache))
                    {
                        pending.Add((key, item.IconCache));
                    }
                }

                Icons.Visibility = shown == 0 ? Visibility.Collapsed : Visibility.Visible;

                PositionAndShow(tickCenterX, top, workDip);

                // 未命中内存缓存的图标丢去后台解码，绝不在悬停滑轨时阻塞 UI 线程读盘
                if (pending.Count > 0)
                {
                    _ = Task.Run(() =>
                    {
                        var loaded = new List<ImageSource>(pending.Count);
                        foreach (var (key, cachePath) in pending)
                        {
                            var img = IconSnapshot.Load(cachePath, 64);
                            if (img != null)
                            {
                                IconMemory.Put(key, img);
                                loaded.Add(img);
                            }
                        }

                        if (loaded.Count == 0) return;

                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (version != _version || !IsVisible) return;

                            foreach (var img in loaded)
                            {
                                if (Icons.Children.Count >= MaxIcons) break;
                                Icons.Children.Add(MakeIcon(img));
                            }

                            if (Icons.Children.Count > 0)
                            {
                                Icons.Visibility = Visibility.Visible;
                                PositionAndShow(tickCenterX, top, workDip);
                            }
                        }));
                    });
                }
            }
            catch (Exception ex)
            {
                Log.Write("hint FAILED: " + ex);
            }
        }

        private static Image MakeIcon(ImageSource src) => new()
        {
            Source = src,
            Width = IconSide,
            Height = IconSide,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 0, 7, 0)
        };

        private void PositionAndShow(double tickCenterX, double top, Rect workDip)
        {
            // 尺寸要等窗口真正显示后才是准的，所以先透明显示、量完再定位，避免偏一格
            Opacity = 0;
            if (!IsVisible) Show();
            UpdateLayout();

            double w = ActualWidth;
            double left = Math.Max(workDip.Left + 6, Math.Min(tickCenterX - w / 2, workDip.Right - 6 - w));

            Left = left;
            Top = top;
            Opacity = 1;
        }

        public void HideHint()
        {
            _version++;
            if (IsVisible) Hide();
        }
    }
}
