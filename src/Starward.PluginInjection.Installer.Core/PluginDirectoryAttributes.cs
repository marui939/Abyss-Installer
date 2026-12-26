namespace Starward.PluginInjection.Installer;

public static class PluginDirectoryAttributes
{
    public static bool Apply(string directory, bool hidden, out string? error)
    {
        error = null;
        try
        {
            string full = Path.GetFullPath(directory);
            InstallerPathSafety.EnsureNoReparsePoints(full);
            if (File.Exists(full))
            {
                error = $"所选插件安装位置是一个文件，无法设置为文件夹：{full}";
                return false;
            }
            Directory.CreateDirectory(full);
            FileAttributes attributes = File.GetAttributes(full);
            FileAttributes updated = hidden
                ? attributes | FileAttributes.Hidden
                : attributes & ~FileAttributes.Hidden;
            if (updated != attributes)
            {
                File.SetAttributes(full, updated);
            }
            bool isHidden = (File.GetAttributes(full) & FileAttributes.Hidden) != 0;
            if (isHidden != hidden)
            {
                error = hidden ? "未能将插件文件夹设置为隐藏。" : "未能取消插件文件夹的隐藏属性。";
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            error = ex.Message;
            return false;
        }
    }
}
