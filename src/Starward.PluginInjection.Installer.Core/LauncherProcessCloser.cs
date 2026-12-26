using System.Diagnostics;

namespace Starward.PluginInjection.Installer;

public static class LauncherProcessCloser
{
    public static int CloseStarward(string? installDirectory)
    {
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            return 0;
        }
        return CloseProcesses(["Starward"], installDirectory);
    }

    public static int CloseMiHoYoLauncher(string? installDirectory)
    {
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            return 0;
        }
        return CloseProcesses(["HYP", "HYPHelper", "launcher", "HYUpdater"], installDirectory);
    }

    private static int CloseProcesses(string[] names, string installDirectory)
    {
        string root = Path.GetFullPath(installDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var targets = new List<Process>();
        foreach (string name in names)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(name);
            }
            catch (Exception)
            {
                continue;
            }
            foreach (Process process in processes)
            {
                bool keep = false;
                try
                {
                    if (process.HasExited)
                    {
                        continue;
                    }
                    string? path = process.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(path) && Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    {
                        targets.Add(process);
                        keep = true;
                    }
                }
                catch (Exception)
                {
                }
                finally
                {
                    if (!keep)
                    {
                        process.Dispose();
                    }
                }
            }
        }
        int closed = 0;
        foreach (Process process in targets)
        {
            try
            {
                if (process.HasExited)
                {
                    continue;
                }
                try
                {
                    process.CloseMainWindow();
                    if (process.WaitForExit(1200))
                    {
                        closed++;
                        continue;
                    }
                }
                catch (Exception)
                {
                }
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(3500);
                }
                if (process.HasExited)
                {
                    closed++;
                }
            }
            catch (Exception)
            {
            }
            finally
            {
                process.Dispose();
            }
        }
        if (closed > 0)
        {
            Thread.Sleep(180);
        }
        return closed;
    }
}
