using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Nook;

public sealed class ItemData
{
    public string Path { get; set; } = "";
    public string? OriginalPath { get; set; }
    public string? IconCache { get; set; }
}

public sealed class DrawerData
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "抽屉";
    public double Left { get; set; } = double.NaN;
    public double Top { get; set; } = double.NaN;
    public double Width { get; set; } = 680;
    public double Height { get; set; } = 500;
    public List<ItemData> Items { get; set; } = new();
    public string IconSize { get; set; } = "medium";
    public bool Pinned { get; set; }
}

public sealed class AppState
{
    public List<DrawerData> Drawers { get; set; } = new();
    public bool AlwaysOnTop { get; set; } = true;
    public bool HoverToOpen { get; set; } = true;
    public bool RailAlwaysVisible { get; set; }
    public bool CloseOnLeave { get; set; } = true;
    public string AccentColor { get; set; } = "#E9B872";
}

public static class Store
{
    public static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Nook");
    private static readonly string FilePath = Path.Combine(DataDir, "drawers.json");
    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static AppState Load()
    {
        try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<AppState>(File.ReadAllText(FilePath), Opts) ?? new(); }
        catch (Exception ex) { Log.Write("load failed: " + ex.Message); }
        return new AppState();
    }

    public static string ToJson(AppState state) => JsonSerializer.Serialize(state, Opts);

    public static AppState? FromJson(string json)
    {
        try { return JsonSerializer.Deserialize<AppState>(json, Opts); }
        catch (Exception ex) { Log.Write("parse json failed: " + ex.Message); return null; }
    }

    public static void Save(AppState state)
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, Opts));
            File.Move(tmp, FilePath, true);
        }
        catch (Exception ex) { Log.Write("save failed: " + ex.Message); }
    }
}

/// <summary>同卷原子移动桌面文件进抽屉目录，永不删除，随时可安全搬回。</summary>
internal static class ItemStore
{
    private const long MaxMoveBytes = 300L * 1024 * 1024;
    public static string Root => Path.Combine(Store.DataDir, "items");

    public static string RootForSource(string sourcePath)
    {
        try
        {
            string sv = Path.GetPathRoot(sourcePath) ?? "", av = Path.GetPathRoot(Root) ?? "";
            if (sv.Length == 0 || string.Equals(sv, av, StringComparison.OrdinalIgnoreCase)) return Root;
            string alt = Path.Combine(sv, ".nook-items");
            Directory.CreateDirectory(alt);
            try { File.SetAttributes(alt, FileAttributes.Hidden | FileAttributes.System); } catch { }
            return alt;
        }
        catch { return Root; }
    }

    public static string FolderFor(string drawerId, string? sourcePath = null)
    {
        string dir = Path.Combine(sourcePath == null ? Root : RootForSource(sourcePath), drawerId);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static bool SameVolume(string a, string b) =>
        string.Equals(Path.GetPathRoot(a) ?? "", Path.GetPathRoot(b) ?? "", StringComparison.OrdinalIgnoreCase);

    public static bool TryMoveIn(string source, string drawerId, out string storedPath)
    {
        storedPath = source;
        try
        {
            bool isDir = Directory.Exists(source), isFile = File.Exists(source);
            if (!isDir && !isFile) return false;
            if (isFile && new FileInfo(source).Length > MaxMoveBytes) return false;

            string dir = FolderFor(drawerId, source);
            string name = isDir ? new DirectoryInfo(source).Name : new FileInfo(source).Name;
            string? target = Unique(Path.Combine(dir, name), isDir);
            if (target == null) return false;

            if (isDir)
            {
                if (!SameVolume(source, target)) return false;
                Directory.Move(source, target);
            }
            else File.Move(source, target);

            storedPath = target;
            Log.Write($"moved in: {source} -> {target}");
            return true;
        }
        catch (Exception ex) { Log.Write($"move in failed {source}: {ex.Message}"); return false; }
    }

    public static bool MoveBack(ItemData item)
    {
        if (item == null || string.IsNullOrEmpty(item.OriginalPath)) return true;
        try
        {
            bool isDir = Directory.Exists(item.Path), isFile = File.Exists(item.Path);
            if (!isDir && !isFile) { item.OriginalPath = null; return true; }

            string parent = Path.GetDirectoryName(item.OriginalPath) ?? "";
            if (parent.Length > 0) Directory.CreateDirectory(parent);

            string? target = Unique(item.OriginalPath, isDir);
            if (target == null) return false;
            if (isDir) Directory.Move(item.Path, target); else File.Move(item.Path, target);

            Log.Write($"moved back: {item.Path} -> {target}");
            item.Path = target;
            item.OriginalPath = null;
            return true;
        }
        catch (Exception ex) { Log.Write($"move back failed {item.Path}: {ex.Message}"); return false; }
    }

    private static string? Unique(string desired, bool isDir)
    {
        try
        {
            static bool Taken(string p) => File.Exists(p) || Directory.Exists(p);
            if (!Taken(desired)) return desired;
            string dir = Path.GetDirectoryName(desired) ?? "";
            string stem = isDir ? Path.GetFileName(desired) : Path.GetFileNameWithoutExtension(desired);
            string ext = isDir ? "" : Path.GetExtension(desired);
            for (int i = 2; i < 1000; i++)
            {
                string c = Path.Combine(dir, $"{stem} ({i}){ext}");
                if (!Taken(c)) return c;
            }
            return Path.Combine(dir, $"{stem} ({Guid.NewGuid():N}){ext}");
        }
        catch { return null; }
    }
}

internal static class BackupService
{
    public static string AutoDir => Path.Combine(Store.DataDir, "backups");
    public static string SuggestName() => $"nook-{DateTime.Now:yyyyMMdd-HHmm}.zip";

    public static string Create(AppState state, string targetPath)
    {
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(targetPath)) File.Delete(targetPath);

        using var zip = ZipFile.Open(targetPath, ZipArchiveMode.Create);
        WriteText(zip, "drawers.json", Store.ToJson(state));

        var icons = state.Drawers.SelectMany(d => d.Items).Select(i => i.IconCache)
            .Where(p => !string.IsNullOrEmpty(p) && File.Exists(p)).Distinct().ToList();
        var index = new StringBuilder();
        foreach (string icon in icons!)
        {
            string key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(icon.ToLowerInvariant())))[..12].ToLowerInvariant() + ".png";
            zip.CreateEntryFromFile(icon, "icons/" + key, CompressionLevel.Optimal);
            index.AppendLine($"{key}|{icon}");
        }
        WriteText(zip, "icons/index.txt", index.ToString());
        int count = state.Drawers.Sum(d => d.Items.Count);
        WriteText(zip, "manifest.txt", $"Nook backup\ncreated={DateTime.Now:yyyy-MM-dd HH:mm:ss}\ndrawers={state.Drawers.Count}\nitems={count}\nicons={icons.Count}\n");
        return targetPath;
    }

    public static AppState? Restore(string zipPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var se = zip.GetEntry("drawers.json");
            if (se == null) return null;
            using var sr = new StreamReader(se.Open(), Encoding.UTF8);
            var state = Store.FromJson(sr.ReadToEnd());
            if (state == null) return null;

            Directory.CreateDirectory(AutoDir);
            try { Create(Store.Load(), Path.Combine(AutoDir, $"before-restore-{DateTime.Now:yyyyMMdd-HHmmss}.zip")); } catch { }

            var remapped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string restoredDir = Path.Combine(IconSnapshot.Root, "restored");
            if (zip.GetEntry("icons/index.txt") is { } idxEntry)
            {
                Directory.CreateDirectory(restoredDir);
                string rootPrefix = Path.GetFullPath(restoredDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                using var ir = new StreamReader(idxEntry.Open(), Encoding.UTF8);
                while (ir.ReadLine() is { } line)
                {
                    var parts = line.Split('|', 2);
                    if (parts.Length != 2) continue;
                    string safe = Path.GetFileName(parts[0].Trim());
                    if (string.IsNullOrEmpty(safe) || safe != parts[0].Trim() || zip.GetEntry("icons/" + safe) is not { } e) continue;
                    string dest = Path.GetFullPath(Path.Combine(restoredDir, safe));
                    if (!dest.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    try { e.ExtractToFile(dest, true); remapped[parts[1]] = dest; } catch { }
                }
            }

            foreach (var item in state.Drawers.SelectMany(d => d.Items))
                if (!string.IsNullOrEmpty(item.IconCache) && remapped.TryGetValue(item.IconCache, out var mapped))
                    item.IconCache = mapped;

            Store.Save(state);
            return state;
        }
        catch (Exception ex) { Log.Write("restore failed: " + ex.Message); return null; }
    }

    public static string? ReadManifest(string zipPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            if (zip.GetEntry("manifest.txt") is not { } e) return null;
            using var r = new StreamReader(e.Open(), Encoding.UTF8);
            return r.ReadToEnd().Trim();
        }
        catch { return null; }
    }

    private static void WriteText(ZipArchive zip, string entryName, string content)
    {
        using var s = zip.CreateEntry(entryName).Open();
        byte[] b = Encoding.UTF8.GetBytes(content);
        s.Write(b, 0, b.Length);
    }
}

internal static class Startup
{
    public static bool IsEnabled
    {
        get
        {
            try { var f = GetFolder(); if (f == null) return false; f.GetType().InvokeMember("GetTask", BindingFlags.InvokeMethod, null, f, new object[] { "Nook" }); return true; }
            catch { return false; }
        }
    }

    public static bool SetEnabled(bool on)
    {
        try
        {
            var f = GetFolder();
            if (f == null) return false;
            if (on)
            {
                string exe = Environment.ProcessPath ?? "";
                if (exe.Length == 0) return false;
                f.GetType().InvokeMember("RegisterTask", BindingFlags.InvokeMethod, null, f, new object?[] { "Nook", TaskXml(exe), 6, null, null, 3 });
            }
            else f.GetType().InvokeMember("DeleteTask", BindingFlags.InvokeMethod, null, f, new object[] { "Nook", 0 });
            return true;
        }
        catch (Exception ex) { Log.Write("autostart failed: " + ex.Message); return false; }
    }

    private static object? GetFolder()
    {
        var t = Type.GetTypeFromProgID("Schedule.Service");
        var svc = t == null ? null : Activator.CreateInstance(t);
        if (svc == null) return null;
        svc.GetType().InvokeMember("Connect", BindingFlags.InvokeMethod, null, svc, null);
        return svc.GetType().InvokeMember("GetFolder", BindingFlags.InvokeMethod, null, svc, new object[] { "\\" });
    }

    private static string TaskXml(string exe)
    {
        var who = WindowsIdentity.GetCurrent();
        string sid = SecurityElement.Escape(who.User?.Value ?? "") ?? "";
        string user = SecurityElement.Escape(who.Name) ?? "";
        string cmd = SecurityElement.Escape(exe) ?? "";
        return "<?xml version=\"1.0\" encoding=\"UTF-16\"?><Task version=\"1.3\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" +
               "<RegistrationInfo><Description>Nook 开机自启</Description><URI>\\Nook</URI></RegistrationInfo>" +
               $"<Principals><Principal id=\"Author\"><UserId>{sid}</UserId><LogonType>InteractiveToken</LogonType></Principal></Principals>" +
               "<Settings><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>" +
               "<ExecutionTimeLimit>PT0S</ExecutionTimeLimit><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><StartWhenAvailable>true</StartWhenAvailable></Settings>" +
               $"<Triggers><LogonTrigger><UserId>{user}</UserId></LogonTrigger></Triggers><Actions Context=\"Author\"><Exec><Command>{cmd}</Command></Exec></Actions></Task>";
    }
}

internal static class Log
{
    public static readonly string FilePath = Path.Combine(Path.GetTempPath(), "nook.log");
    private static readonly string OldPath = Path.Combine(Path.GetTempPath(), "nook.old.log");
    private static readonly ConcurrentQueue<string> Queue = new();
    private static readonly AutoResetEvent Signal = new(false);
    private static int _writes;

    static Log()
    {
        Rotate();
        new Thread(() => { while (true) { Signal.WaitOne(1000); Flush(); } })
        { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Nook.Log" }.Start();
    }

    public static void Write(string msg) { Queue.Enqueue($"{DateTime.Now:HH:mm:ss.fff}  {msg}\r\n"); Signal.Set(); }

    public static void Flush()
    {
        if (Queue.IsEmpty) return;
        var sb = new StringBuilder();
        while (Queue.TryDequeue(out var line)) { sb.Append(line); _writes++; }
        if (sb.Length == 0) return;
        try { if (_writes >= 200) { _writes = 0; Rotate(); } File.AppendAllText(FilePath, sb.ToString()); } catch { }
    }

    private static void Rotate()
    {
        try { var f = new FileInfo(FilePath); if (f.Exists && f.Length > 2L * 1024 * 1024) File.Move(FilePath, OldPath, true); } catch { }
    }
}
