using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace Nook;

internal static class DesktopIcon
{
    public static bool IsOnDesktop(string path)
    {
        try
        {
            string dir = (Path.GetDirectoryName(path) ?? "").TrimEnd(Path.DirectorySeparatorChar);
            return string.Equals(dir, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                || string.Equals(dir, Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}

/// <summary>识别并打开「此电脑 / 回收站」等 ::{GUID} 虚拟 Shell 对象。</summary>
internal static class ShellItem
{
    public const string RecycleBin = "::{645FF040-5081-101B-9F08-00AA002F954E}";
    public const string ThisPc = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";

    public static bool IsShellPath(string path) => path.StartsWith("::", StringComparison.Ordinal);

    public static string? GetDisplayName(string parsingName)
    {
        object? item = null;
        IntPtr namePtr = IntPtr.Zero;
        try
        {
            Native.SHCreateItemFromParsingName(parsingName, IntPtr.Zero, typeof(Native.IShellItem).GUID, out item);
            if (item is not Native.IShellItem shellItem) return null;
            shellItem.GetDisplayName(Native.SIGDN_NORMALDISPLAY, out namePtr);
            return namePtr == IntPtr.Zero ? null : Marshal.PtrToStringUni(namePtr);
        }
        catch { return null; }
        finally
        {
            if (namePtr != IntPtr.Zero) Native.CoTaskMemFree(namePtr);
            if (item != null) try { Marshal.ReleaseComObject(item); } catch { }
        }
    }

    public static bool Open(string path)
    {
        if (!IsShellPath(path)) return false;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); return true; } catch { }

        string? alias = path.ToUpperInvariant() switch
        {
            RecycleBin => "shell:RecycleBinFolder",
            ThisPc => "shell:MyComputerFolder",
            _ => null
        };
        if (alias == null) return false;
        try { Process.Start("explorer.exe", alias); return true; } catch { return false; }
    }
}

/// <summary>解析 Explorer 拖出的 Shell IDList Array，还原为 ::{GUID} 路径。</summary>
internal static class ShellDrop
{
    private const string IdListFormat = "Shell IDList Array";

    public static bool HasIdList(IDataObject data) { try { return data.GetDataPresent(IdListFormat); } catch { return false; } }

    public static List<string> Read(IDataObject data)
    {
        var result = new List<string>();
        byte[]? bytes;
        try { bytes = data.GetData(IdListFormat) is MemoryStream ms ? ms.ToArray() : null; }
        catch { return result; }
        if (bytes == null || bytes.Length < 12) return result;

        int cidl = BitConverter.ToInt32(bytes, 0);
        if (cidl <= 0 || cidl > 256) return result;

        var offsets = new List<int>(cidl + 1);
        for (int i = 0; i <= cidl && 4 + i * 4 + 4 <= bytes.Length; i++)
            offsets.Add(BitConverter.ToInt32(bytes, 4 + i * 4));
        if (offsets.Count < 2 || offsets[0] <= 0 || offsets[0] >= bytes.Length - 2) return result;

        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            IntPtr basePtr = handle.AddrOfPinnedObject(), parent = basePtr + offsets[0];
            for (int i = 1; i < offsets.Count; i++)
            {
                if (offsets[i] <= 0 || offsets[i] >= bytes.Length - 2) continue;
                IntPtr combined = Native.ILCombine(parent, basePtr + offsets[i]);
                if (combined == IntPtr.Zero) continue;

                IntPtr namePtr = IntPtr.Zero;
                try
                {
                    if (Native.SHGetNameFromIDList(combined, Native.SIGDN_DESKTOPABSOLUTEPARSING, out namePtr) == 0 && namePtr != IntPtr.Zero)
                    {
                        string? name = Marshal.PtrToStringUni(namePtr);
                        if (!string.IsNullOrWhiteSpace(name)) result.Add(name);
                    }
                }
                finally
                {
                    if (namePtr != IntPtr.Zero) Native.CoTaskMemFree(namePtr);
                    Native.ILFree(combined);
                }
            }
        }
        catch (Exception ex) { Log.Write("idlist parse failed: " + ex.Message); }
        finally { handle.Free(); }
        return result;
    }
}
