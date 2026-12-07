using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DPixelFormat = System.Drawing.Imaging.PixelFormat;

namespace Nook;

/// <summary>抓取抽屉背后桌面像素，缩小 + 三遍盒式模糊 + 去饱和后交由 WPF GPU 硬件缩放。</summary>
internal static class Glass
{
    public static BitmapSource? Capture(int x, int y, int w, int h, out int signature, int prevSig = 0, bool hasPrev = false)
    {
        signature = prevSig;
        if (w <= 0 || h <= 0) return null;

        try
        {
            using var full = new Bitmap(w, h, DPixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(full))
                g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);

            int sw = Math.Max(1, w / 5), sh = Math.Max(1, h / 5);
            using var small = new Bitmap(sw, sh, DPixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(full, new Rectangle(0, 0, sw, sh));
            }

            return BlurAndConvert(small, ref signature, prevSig, hasPrev);
        }
        catch { return null; }
    }

    private static unsafe BitmapSource? BlurAndConvert(Bitmap bmp, ref int signature, int prevSig, bool hasPrev)
    {
        int w = bmp.Width, h = bmp.Height, count = w * h;
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, DPixelFormat.Format32bppArgb);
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
                    if ((px[0] | px[1] | px[2]) != 0) allZero = false;
                    hash = ((hash ^ px[0]) * 16777619u ^ px[1]) * 16777619u;
                    hash = (hash ^ px[2]) * 16777619u;
                }
            }

            if (allZero && hasPrev) return null;
            signature = unchecked((int)hash);
            if (hasPrev && signature == prevSig) return null;

            byte[] r = new byte[count], g = new byte[count], b = new byte[count], tmp = new byte[count];
            for (int y = 0; y < h; y++)
            {
                byte* row = scan0 + y * stride;
                for (int x = 0, o = y * w; x < w; x++)
                {
                    byte* px = row + x * 4;
                    b[o + x] = px[0]; g[o + x] = px[1]; r[o + x] = px[2];
                }
            }

            for (int p = 0; p < 3; p++)
            {
                BoxPass(r, tmp, w, h, 7);
                BoxPass(g, tmp, w, h, 7);
                BoxPass(b, tmp, w, h, 7);
            }

            byte[] outBuf = new byte[count * 4];
            for (int i = 0, o = 0; i < count; i++, o += 4)
            {
                float lum = b[i] * 0.114f + g[i] * 0.587f + r[i] * 0.299f;
                outBuf[o]     = (byte)(b[i] + (lum - b[i]) * 0.18f);
                outBuf[o + 1] = (byte)(g[i] + (lum - g[i]) * 0.18f);
                outBuf[o + 2] = (byte)(r[i] + (lum - r[i]) * 0.18f);
                outBuf[o + 3] = 255;
            }

            var src = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, outBuf, w * 4);
            src.Freeze();
            return src;
        }
        finally { bmp.UnlockBits(data); }
    }

    private static void BoxPass(byte[] ch, byte[] tmp, int w, int h, int r)
    {
        int d = r * 2 + 1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w, sum = 0;
            for (int i = -r; i <= r; i++) sum += ch[row + Math.Clamp(i, 0, w - 1)];
            for (int x = 0; x < w; x++)
            {
                tmp[row + x] = (byte)(sum / d);
                sum += ch[row + Math.Clamp(x + r + 1, 0, w - 1)] - ch[row + Math.Clamp(x - r, 0, w - 1)];
            }
        }
        for (int x = 0; x < w; x++)
        {
            int sum = 0;
            for (int i = -r; i <= r; i++) sum += tmp[Math.Clamp(i, 0, h - 1) * w + x];
            for (int y = 0; y < h; y++)
            {
                ch[y * w + x] = (byte)(sum / d);
                sum += tmp[Math.Clamp(y + r + 1, 0, h - 1) * w + x] - tmp[Math.Clamp(y - r, 0, h - 1) * w + x];
            }
        }
    }
}
