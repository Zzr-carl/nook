using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DPixelFormat = System.Drawing.Imaging.PixelFormat;

namespace Nook
{
    /// <summary>
    /// 抓取抽屉背后的桌面像素并做真实模糊。
    /// 不依赖系统 acrylic——自己算模糊半径和去饱和，玻璃质感完全可控。
    /// </summary>
    internal static class Glass
    {
        public static BitmapSource? Capture(int x, int y, int w, int h) => Capture(x, y, w, h, out _);

        public static BitmapSource? Capture(
            int x, int y, int w, int h, out int signature,
            int previousSignature = 0, bool hasPrevious = false)
        {
            signature = previousSignature;
            if (w <= 0 || h <= 0) return null;

            try
            {
                using var full = new Bitmap(w, h, DPixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(full))
                {
                    g.CopyFromScreen(x, y, 0, 0, new System.Drawing.Size(w, h), CopyPixelOperation.SourceCopy);
                }

                // 缩小 → 采样判重 → 模糊 → 直接交由 WPF GPU 缩放，免去 CPU 放大和 LOH 大对象分配
                int sw = Math.Max(1, w / 5);
                int sh = Math.Max(1, h / 5);

                using var small = new Bitmap(sw, sh, DPixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(full, new Rectangle(0, 0, sw, sh));
                }

                // 一次 LockBits 扫描算指纹 + 检全黑，避免 GetPixel 逐像素加锁
                (int sig, bool allZero) = ComputeSignature(small);

                // 排除截屏失败时桌面区域会返纯零黑帧；只在已有旧图时忽略它，不误伤深色壁纸
                if (allZero && hasPrevious) return null;

                signature = sig;

                // 画面没变直接短路，省掉模糊、去饱和与位图分配
                if (hasPrevious && signature == previousSignature) return null;

                Blur(small, 7, 3);
                Desaturate(small, 0.18f);

                return ToSource(small);
            }
            catch
            {
                return null;
            }
        }

        private static unsafe (int signature, bool allZero) ComputeSignature(Bitmap bmp)
        {
            int w = bmp.Width, h = bmp.Height;
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, DPixelFormat.Format32bppArgb);
            try
            {
                byte* scan0 = (byte*)data.Scan0;
                int stride = data.Stride;
                uint hash = 2166136261u;
                bool allZero = true;

                for (int y = 0; y < h; y += 3)
                {
                    byte* row = scan0 + y * stride;
                    for (int x = 0; x < w; x += 3)
                    {
                        byte* px = row + x * 4;
                        byte b = px[0], g = px[1], r = px[2];
                        if ((r | g | b) != 0) allZero = false;

                        hash ^= b; hash *= 16777619u;
                        hash ^= g; hash *= 16777619u;
                        hash ^= r; hash *= 16777619u;
                    }
                }

                return (unchecked((int)hash), allZero);
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }

        // 三遍盒式模糊 ≈ 高斯
        private static unsafe void Blur(Bitmap bmp, int radius, int passes)
        {
            if (radius < 1) return;

            int w = bmp.Width, h = bmp.Height;
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, DPixelFormat.Format32bppArgb);
            try
            {
                int count = w * h;
                byte* scan0 = (byte*)data.Scan0;
                int stride = data.Stride;

                byte[] r = new byte[count];
                byte[] g = new byte[count];
                byte[] b = new byte[count];
                byte[] a = new byte[count];

                for (int y = 0; y < h; y++)
                {
                    byte* row = scan0 + y * stride;
                    int o = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        byte* px = row + x * 4;
                        b[o + x] = px[0];
                        g[o + x] = px[1];
                        r[o + x] = px[2];
                        a[o + x] = px[3];
                    }
                }

                byte[] tmp = new byte[count];
                for (int p = 0; p < passes; p++)
                {
                    BoxH(r, tmp, w, h, radius);
                    BoxH(g, tmp, w, h, radius);
                    BoxH(b, tmp, w, h, radius);
                    BoxH(a, tmp, w, h, radius);

                    BoxV(r, tmp, w, h, radius);
                    BoxV(g, tmp, w, h, radius);
                    BoxV(b, tmp, w, h, radius);
                    BoxV(a, tmp, w, h, radius);
                }

                for (int y = 0; y < h; y++)
                {
                    byte* row = scan0 + y * stride;
                    int o = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        byte* px = row + x * 4;
                        px[0] = b[o + x];
                        px[1] = g[o + x];
                        px[2] = r[o + x];
                        px[3] = a[o + x];
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }

        private static void BoxH(byte[] src, byte[] dst, int w, int h, int radius)
        {
            int diameter = radius * 2 + 1;
            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                int sum = 0;
                for (int i = -radius; i <= radius; i++)
                    sum += src[row + Clamp(i, 0, w - 1)];

                for (int x = 0; x < w; x++)
                {
                    dst[row + x] = (byte)(sum / diameter);
                    sum -= src[row + Clamp(x - radius, 0, w - 1)];
                    sum += src[row + Clamp(x + radius + 1, 0, w - 1)];
                }
            }
        }

        private static void BoxV(byte[] src, byte[] dst, int w, int h, int radius)
        {
            int diameter = radius * 2 + 1;
            for (int x = 0; x < w; x++)
            {
                int sum = 0;
                for (int i = -radius; i <= radius; i++)
                    sum += src[Clamp(i, 0, h - 1) * w + x];

                for (int y = 0; y < h; y++)
                {
                    dst[y * w + x] = (byte)(sum / diameter);
                    sum -= src[Clamp(y - radius, 0, h - 1) * w + x];
                    sum += src[Clamp(y + radius + 1, 0, h - 1) * w + x];
                }
            }
        }

        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);

        // 玻璃背后的颜色要退一步，别跟前景抢戏
        private static unsafe void Desaturate(Bitmap bmp, float amount)
        {
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadWrite, DPixelFormat.Format32bppArgb);
            try
            {
                byte* scan0 = (byte*)data.Scan0;
                int stride = data.Stride;
                for (int y = 0; y < bmp.Height; y++)
                {
                    byte* row = scan0 + y * stride;
                    for (int x = 0; x < bmp.Width; x++)
                    {
                        byte* px = row + x * 4;
                        float lum = px[0] * 0.114f + px[1] * 0.587f + px[2] * 0.299f;
                        px[0] = (byte)(px[0] + (lum - px[0]) * amount);
                        px[1] = (byte)(px[1] + (lum - px[1]) * amount);
                        px[2] = (byte)(px[2] + (lum - px[2]) * amount);
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }

        private static BitmapSource ToSource(Bitmap bmp)
        {
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, DPixelFormat.Format32bppArgb);
            try
            {
                int len = data.Stride * bmp.Height;
                byte[] buffer = new byte[len];
                Marshal.Copy(data.Scan0, buffer, 0, len);

                BitmapSource src = BitmapSource.Create(
                    bmp.Width, bmp.Height, 96, 96, PixelFormats.Bgra32, null, buffer, data.Stride);
                src.Freeze();
                return src;
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }
    }
}
