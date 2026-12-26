using Starward.PluginInjection;

namespace Starward.PluginInjection.Installer;

public static class InstallerWorkspace
{
    public static string Root => AbyssProgramData.InstallerWorkDirectory;

    public static void EnsureRoot()
    {
        AbyssProgramData.EnsureRoot();
        AbyssProgramData.EnsureProtectedDirectory(Root, allowUsersRead: false);
    }
}

public static class InstallerPathSafety
{
    public static bool HasReparsePointInExistingPath(string? path)
    {
        string current;
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return true;
            }
            current = Path.GetFullPath(path);
        }
        catch
        {
            return true;
        }
        while (!string.IsNullOrEmpty(current))
        {
            try
            {
                if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
            }
            catch
            {
                return true;
            }
            string? parent = Path.GetDirectoryName(current);
            if (parent is null || parent == current)
            {
                break;
            }
            current = parent;
        }
        return false;
    }

    public static void EnsureNoReparsePoints(string? path)
    {
        if (HasReparsePointInExistingPath(path))
        {
            throw new IOException($"路径包含重解析点，已拒绝操作：{path}");
        }
    }
}
