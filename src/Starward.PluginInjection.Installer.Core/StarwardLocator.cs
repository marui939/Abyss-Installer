using System.Diagnostics;
using System.Security;
using Microsoft.Win32;

namespace Starward.PluginInjection.Installer;

public enum StarwardInstallStatus
{
    Found,
    NotFound,
    Incomplete,
}

public sealed record StarwardInstallation(StarwardInstallStatus Status, string? InstallDirectory, string? Version, string? Detail);

public static class StarwardVersion
{
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }
        string normalized = value.Trim();
        int metadata = normalized.IndexOf('+');
        if (metadata >= 0)
        {
            normalized = normalized[..metadata];
        }
        while (normalized.EndsWith(".0", StringComparison.Ordinal) && normalized.Count(c => c == '.') > 1)
        {
            normalized = normalized[..^2];
        }
        return normalized.Trim();
    }

    public static bool Matches(string? installedVersion, string? expectedVersion)
    {
        string installed = Normalize(installedVersion);
        string expected = Normalize(expectedVersion);
        if (installed.Length == 0 || expected.Length == 0)
        {
            return true;
        }
        return string.Equals(installed, expected, StringComparison.OrdinalIgnoreCase);
    }
}

public static class StarwardLocator
{
    private const string ProductName = "Starward";

    private const string ExecutableName = "Starward.exe";

    public static StarwardInstallation Locate()
    {
        var recorded = new List<string>();
        bool registryRecordFound = false;
        if (OperatingSystem.IsWindows())
        {
            foreach (RegistryHive hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            {
                foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                {
                    ReadUninstallRecords(hive, view, recorded, ref registryRecordFound);
                }
            }
        }
        return ResolveInstallation(recorded, registryRecordFound, GetDefaultDirectories());
    }

    public static StarwardInstallation ResolveInstallation(
        IEnumerable<string> recordedDirectories,
        bool registryRecordFound,
        IEnumerable<string> fallbackDirectories)
    {
        var recorded = new List<string>();
        foreach (string? raw in recordedDirectories)
        {
            string? directory = NormalizeDirectory(raw);
            if (directory is not null && !recorded.Contains(directory, StringComparer.OrdinalIgnoreCase))
            {
                recorded.Add(directory);
            }
        }
        foreach (string directory in recorded)
        {
            if (HasStarward(directory))
            {
                return new StarwardInstallation(StarwardInstallStatus.Found, directory, ReadVersion(directory), null);
            }
        }
        foreach (string? raw in fallbackDirectories)
        {
            string? directory = NormalizeDirectory(raw);
            if (directory is not null && HasStarward(directory))
            {
                return new StarwardInstallation(StarwardInstallStatus.Found, directory, ReadVersion(directory), null);
            }
        }
        if (registryRecordFound)
        {
            string? detail = recorded.Count > 0 ? recorded[0] : null;
            return new StarwardInstallation(StarwardInstallStatus.Incomplete, detail, null, "检测到 Starward 的安装记录，但安装目录中缺少 Starward.exe。");
        }
        return new StarwardInstallation(StarwardInstallStatus.NotFound, null, null, null);
    }

    public static string? ReadVersion(string installDirectory)
    {
        try
        {
            string exe = Path.Combine(installDirectory, ExecutableName);
            if (!File.Exists(exe))
            {
                return null;
            }
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(exe);
            string? version = info.ProductVersion;
            if (string.IsNullOrWhiteSpace(version))
            {
                version = info.FileVersion;
            }
            return string.IsNullOrWhiteSpace(version) ? null : version.Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return null;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void ReadUninstallRecords(RegistryHive hive, RegistryView view, List<string> recorded, ref bool registryRecordFound)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall is null)
            {
                return;
            }
            foreach (string subKeyName in uninstall.GetSubKeyNames())
            {
                try
                {
                    using RegistryKey? subKey = uninstall.OpenSubKey(subKeyName);
                    if (subKey is null)
                    {
                        continue;
                    }
                    string? displayName = subKey.GetValue("DisplayName") as string;
                    if (!string.Equals(displayName?.Trim(), ProductName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    registryRecordFound = true;
                    foreach (string valueName in new[] { "InstallLocation", "DisplayIcon", "UninstallString" })
                    {
                        string? directory = ExtractDirectory(subKey.GetValue(valueName));
                        if (directory is not null)
                        {
                            recorded.Add(directory);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or PlatformNotSupportedException)
        {
        }
    }

    private static string? ExtractDirectory(object? rawValue)
    {
        if (rawValue is not string raw || string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        string value = Environment.ExpandEnvironmentVariables(raw.Trim());
        string path;
        if (value.StartsWith('"'))
        {
            int closingQuote = value.IndexOf('"', 1);
            if (closingQuote < 1)
            {
                return null;
            }
            path = value[1..closingQuote];
        }
        else
        {
            int exeIndex = value.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIndex >= 0)
            {
                path = value[..(exeIndex + 4)];
            }
            else
            {
                path = value.Trim();
                int comma = path.LastIndexOf(',');
                if (comma > 0 && int.TryParse(path[(comma + 1)..].Trim(), out _))
                {
                    path = path[..comma].Trim();
                }
            }
        }
        path = path.Trim().Trim('"');
        if (path.Length == 0)
        {
            return null;
        }
        try
        {
            if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                string? parent = Path.GetDirectoryName(Path.GetFullPath(path));
                return parent is null ? null : NormalizeDirectory(parent);
            }
            return NormalizeDirectory(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string? NormalizeDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }
        try
        {
            string path = Environment.ExpandEnvironmentVariables(directory.Trim().Trim('"'));
            string full = Path.GetFullPath(path);
            string root = Path.GetPathRoot(full) ?? "";
            return full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool HasStarward(string directory)
    {
        try
        {
            return File.Exists(Path.Combine(directory, ExecutableName));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static IEnumerable<string> GetDefaultDirectories()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            yield return Path.Combine(programFiles, ProductName);
        }
        string? programFilesX86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
        if (!string.IsNullOrWhiteSpace(programFilesX86))
        {
            yield return Path.Combine(programFilesX86, ProductName);
        }
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            yield return Path.Combine(localAppData, "Programs", ProductName);
        }
    }
}

public static class StarwardProcess
{
    public static bool IsRunning()
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName("Starward");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
        try
        {
            foreach (Process process in processes)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        return true;
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                }
            }
            return false;
        }
        finally
        {
            foreach (Process process in processes)
            {
                process.Dispose();
            }
        }
    }
}
