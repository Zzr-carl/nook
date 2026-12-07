using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nook;

internal static class IconProvider
{
    private static readonly Dictionary<string, (long stamp, BitmapSource? img)> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    public static BitmapSource? Get(string path)
    {
        path = path.Replace('/', '\\');
        long stamp = 0;
        try
        {
            var fi = new FileInfo(path);
            if (fi.Exists) stamp = fi.LastWriteTimeUtc.Ticks;
            else { var di = new DirectoryInfo(path); if (di.Exists) stamp = di.LastWriteTimeUtc.Ticks; }
        }
        catch { }

        lock (Gate)
            if (Cache.TryGetValue(path, out var hit) && hit.stamp == stamp && hit.img != null) return hit.img;

        var img = TryLoadImageFile(path) ?? TryShellImage(path) ?? TryLegacyIcon(path);
        lock (Gate) Cache[path] = (stamp, img);
        return img;
    }

    private static BitmapSource Detach(BitmapSource src)
    {
        int w = src.PixelWidth, h = src.PixelHeight;
        if (w <= 0 || h <= 0) return src;
        int stride = w * 4;
        byte[] buf = new byte[stride * h];
        var readable = src.Format == PixelFormats.Bgra32 ? src : new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        readable.CopyPixels(buf, stride, 0);
        var copy = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, buf, stride);
        copy.Freeze();
        return copy;
    }

    private static BitmapSource? TryLoadImageFile(string path)
    {
        if (ShellItem.IsShellPath(path)) return null;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not ("" or ".ico" or ".png" or ".jpg" or ".jpeg" or ".bmp")) return null;
        try
        {
            var dec = BitmapDecoder.Create(new Uri(path), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            if (dec.Frames.Count == 0) return null;
            BitmapSource best = dec.Frames.MaxBy(f => f.PixelWidth * f.PixelHeight)!;
            int maxDim = Math.Max(best.PixelWidth, best.PixelHeight);
            if (maxDim > 128)
            {
                double s = 128.0 / maxDim;
                best = new TransformedBitmap(best, new ScaleTransform(s, s));
            }
            best.Freeze();
            return Detach(best);
        }
        catch { return null; }
    }

    private static BitmapSource? TryShellImage(string path)
    {
        object? item = null;
        IntPtr hbmp = IntPtr.Zero;
        try
        {
            Native.SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(Native.IShellItemImageFactory).GUID, out item);
            if (item is not Native.IShellItemImageFactory factory) return null;
            if (factory.GetImage(new Native.NativeSize(64, 64), Native.SIIGBF_BIGGERSIZEOK, out hbmp) != 0 || hbmp == IntPtr.Zero) return null;
            var src = Imaging.CreateBitmapSourceFromHBitmap(hbmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch { return null; }
        finally
        {
            if (hbmp != IntPtr.Zero) Native.DeleteObject(hbmp);
            if (item != null) try { Marshal.ReleaseComObject(item); } catch { }
        }
    }

    private static BitmapSource? TryLegacyIcon(string path)
    {
        IntPtr hIcon = IntPtr.Zero;
        try
        {
            var shfi = new Native.SHFILEINFO();
            if (Native.SHGetFileInfo(path, 0, ref shfi, (uint)Marshal.SizeOf<Native.SHFILEINFO>(), Native.SHGFI_ICON | Native.SHGFI_LARGEICON) == IntPtr.Zero || shfi.hIcon == IntPtr.Zero)
                return null;
            hIcon = shfi.hIcon;
            var src = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch { return null; }
        finally { if (hIcon != IntPtr.Zero) Native.DestroyIcon(hIcon); }
    }
}

internal static class IconMemory
{
    private static readonly Dictionary<string, ImageSource> Map = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    public static string KeyFor(string? snap, string path) => snap is { Length: > 0 } ? "snap:" + snap : "item:" + path;
    public static ImageSource? Get(string key) { lock (Gate) return Map.TryGetValue(key, out var s) ? s : null; }
    public static void Put(string key, ImageSource? src) { if (src != null) lock (Gate) Map[key] = src; }
    public static void Clear() { lock (Gate) Map.Clear(); }
}

internal static class IconSnapshot
{
    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Nook", "icons");

    public static string PathFor(string drawerId, string key)
    {
        string safe = string.Concat(drawerId.Split(Path.GetInvalidFileNameChars()));
        string dir = Path.Combine(Root, string.IsNullOrEmpty(safe) ? "default" : safe);
        Directory.CreateDirectory(dir);
        string hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key.ToLowerInvariant())))[..10].ToLowerInvariant();
        return Path.Combine(dir, $"icon_{hash}.png");
    }

    public static string? Capture(string sourcePath, string drawerId)
    {
        try
        {
            string? resolved = ShortcutIcon.ResolveSource(sourcePath);
            var img = (resolved != null ? IconProvider.Get(resolved) : null) ?? IconProvider.Get(sourcePath);
            if (img == null) return null;
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(img));
            string target = PathFor(drawerId, sourcePath);
            using (var fs = File.Create(target)) enc.Save(fs);
            return target;
        }
        catch (Exception ex) { Log.Write($"icon snapshot failed {sourcePath}: {ex.Message}"); return null; }
    }

    public static ImageSource? Load(string? pngPath, int decodeTo = 128)
    {
        if (string.IsNullOrEmpty(pngPath) || !File.Exists(pngPath)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bmp.UriSource = new Uri(pngPath);
            bmp.DecodePixelWidth = decodeTo;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    public static void Delete(string? pngPath)
    {
        try { if (!string.IsNullOrEmpty(pngPath) && File.Exists(pngPath)) File.Delete(pngPath); } catch { }
    }
}

internal static class ShortcutIcon
{
    public static string? ResolveSource(string path)
    {
        try
        {
            string ext = Path.GetExtension(path);
            if (ext.Equals(".url", StringComparison.OrdinalIgnoreCase)) return FromUrl(path) ?? SteamIcons.ResolveSource(path);
            if (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase)) return FromLnk(path);
        }
        catch (Exception ex) { Log.Write($"icon resolve failed {path}: {ex.Message}"); }
        return null;
    }

    private static string? FromUrl(string path)
    {
        foreach (string line in File.ReadLines(path))
        {
            if (!line.StartsWith("IconFile=", StringComparison.OrdinalIgnoreCase)) continue;
            string v = Environment.ExpandEnvironmentVariables(line["IconFile=".Length..].Trim().Trim('"'));
            if (v.Length == 0) return null;
            if (!Path.IsPathRooted(v)) v = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path) ?? "", v));
            return File.Exists(v) ? v : null;
        }
        return null;
    }

    private static string? FromLnk(string path)
    {
        var t = Type.GetTypeFromProgID("WScript.Shell");
        if (t == null) return null;
        object? shellObj = null, linkObj = null;
        try
        {
            shellObj = Activator.CreateInstance(t);
            if (shellObj == null) return null;
            linkObj = ((dynamic)shellObj).CreateShortcut(path);
            if (linkObj == null) return null;
            dynamic link = linkObj;

            string loc = ((string)link.IconLocation ?? "").Split(',')[0].Trim().Trim('"');
            if (loc.Length > 0 && File.Exists(loc = Environment.ExpandEnvironmentVariables(loc))) return loc;
            string target = Environment.ExpandEnvironmentVariables((string)link.TargetPath ?? "");
            return target.Length > 0 && File.Exists(target) ? target : null;
        }
        finally
        {
            if (linkObj != null && Marshal.IsComObject(linkObj)) try { Marshal.ReleaseComObject(linkObj); } catch { }
            if (shellObj != null && Marshal.IsComObject(shellObj)) try { Marshal.ReleaseComObject(shellObj); } catch { }
        }
    }
}

internal static class SteamIcons
{
    private static readonly Regex AppIdRe = new(@"(?:rungameid|install|run)/(\d+)", RegexOptions.IgnoreCase);
    private static string? _root;
    private static bool _probed;

    public static string? ResolveSource(string urlFile)
    {
        try
        {
            if (!Path.GetExtension(urlFile).Equals(".url", StringComparison.OrdinalIgnoreCase)) return null;
            string? appId = File.ReadLines(urlFile)
                .Where(l => l.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))
                .Select(l => AppIdRe.Match(l)).FirstOrDefault(m => m.Success)?.Groups[1].Value;
            string? root = SteamRoot();
            if (appId == null || root == null) return null;

            string dir = Path.Combine(root, "appcache", "librarycache", appId);
            if (!Directory.Exists(dir)) return null;
            string? hashImg = Directory.GetFiles(dir, "*.jpg")
                .FirstOrDefault(f => { var n = Path.GetFileNameWithoutExtension(f); return n.Length == 40 && n.All(Uri.IsHexDigit); });
            if (hashImg != null) return hashImg;

            foreach (string name in new[] { "logo.png", "library_600x900.jpg", "header.jpg" })
            {
                string p = Path.Combine(dir, name);
                if (File.Exists(p)) return p;
            }
        }
        catch { }
        return null;
    }

    private static string? SteamRoot()
    {
        if (_probed) return _root;
        _probed = true;
        try
        {
            if (Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) is string s && s.Length > 0)
            {
                s = s.Replace('/', '\\').TrimEnd('\\');
                if (Directory.Exists(s)) return _root = s;
            }
        }
        catch { }
        return _root = new[] { @"C:\Program Files (x86)\Steam", @"C:\Program Files\Steam", @"D:\Steam", @"E:\Steam", @"F:\Steam" }
            .FirstOrDefault(Directory.Exists);
    }
}
