using System;
using System.IO;

namespace Nook
{
    /// <summary>判断路径是否位于当前用户或公共桌面目录。</summary>
    internal static class DesktopIcon
    {
        public static bool IsOnDesktop(string path)
        {
            try
            {
                string dir = (Path.GetDirectoryName(path) ?? "").TrimEnd(Path.DirectorySeparatorChar);

                string user = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar);
                string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar);

                return string.Equals(dir, user, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(dir, common, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }
}
