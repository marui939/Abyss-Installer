using System.Diagnostics;

namespace Starward.PluginInjection.Installer;

public static class ScopedProcessStopper
{
    public static int StopProcessesAtPaths(string processName, params string[] targetPaths)
    {
        var expectedPaths = targetPaths
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => Path.GetFullPath(x))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        int stopped = 0;
        foreach (Process process in Process.GetProcessesByName(processName))
        {
            try
            {
                string? path = process.MainModule?.FileName;
                if (!string.IsNullOrEmpty(path)
                    && expectedPaths.Contains(Path.GetFullPath(path))
                    && !process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    if (process.WaitForExit(3000))
                    {
                        stopped++;
                    }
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
        return stopped;
    }
}
