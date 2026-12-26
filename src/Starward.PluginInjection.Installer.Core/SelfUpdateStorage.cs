namespace Starward.PluginInjection.Installer;

public sealed class SelfUpdateStorage
{
    public const string DirectoryName = "AbyssInstallerUpdate";

    public SelfUpdateStorage(string? baseRoot = null)
    {
        string root = baseRoot ?? Path.Combine(Path.GetTempPath(), DirectoryName);
        BaseRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    public string BaseRoot { get; }

    public string CreateUpdateDirectory()
    {
        if (Directory.Exists(BaseRoot) && (File.GetAttributes(BaseRoot) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("更新临时根目录包含重解析点，已拒绝写入。");
        }
        InstallerPathSafety.EnsureNoReparsePoints(BaseRoot);
        Directory.CreateDirectory(BaseRoot);
        string directory = Path.Combine(BaseRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    public bool IsUpdateDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        try
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            string? parent = Path.GetDirectoryName(full);
            if (!string.Equals(parent, BaseRoot, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            string name = Path.GetFileName(full);
            return name.Length == 32 && Guid.TryParseExact(name, "N", out _);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool IsStrictUpdateFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        try
        {
            string full = Path.GetFullPath(path);
            return IsUpdateDirectory(Path.GetDirectoryName(full));
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool TryDeleteUpdateDirectory(string? directory)
    {
        if (!IsUpdateDirectory(directory))
        {
            return false;
        }
        try
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory!));
            if (!Directory.Exists(full))
            {
                return true;
            }
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0 || InstallerPathSafety.HasReparsePointInExistingPath(full) || ContainsNestedReparsePoint(full))
            {
                return false;
            }
            Directory.Delete(full, recursive: true);
            return !Directory.Exists(full);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool TryDeleteDownloadedFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        try
        {
            string full = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(full);
            if (directory is null || !IsUpdateDirectory(directory))
            {
                return false;
            }
            if (File.Exists(full))
            {
                File.Delete(full);
            }
            return TryDeleteUpdateDirectory(directory);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public int CleanupStaleDirectories(TimeSpan minimumAge)
    {
        if (minimumAge < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumAge));
        }
        if (!Directory.Exists(BaseRoot) || (File.GetAttributes(BaseRoot) & FileAttributes.ReparsePoint) != 0)
        {
            return 0;
        }
        DateTime cutoff = DateTime.UtcNow - minimumAge;
        int deleted = 0;
        try
        {
            foreach (string directory in Directory.EnumerateDirectories(BaseRoot).ToList())
            {
                try
                {
                    FileAttributes attributes = File.GetAttributes(directory);
                    if ((attributes & FileAttributes.ReparsePoint) != 0 || Directory.GetLastWriteTimeUtc(directory) > cutoff)
                    {
                        continue;
                    }
                    if (TryDeleteUpdateDirectory(directory))
                    {
                        deleted++;
                    }
                }
                catch (Exception)
                {
                }
            }
        }
        catch (Exception)
        {
        }
        return deleted;
    }

    private static bool ContainsNestedReparsePoint(string directory)
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
        {
            FileAttributes attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }
            if ((attributes & FileAttributes.Directory) != 0 && ContainsNestedReparsePoint(entry))
            {
                return true;
            }
        }
        return false;
    }
}

public static class SelfUpdateReadiness
{
    public const string RootEnvironmentVariable = "ABYSS_INSTALLER_UPDATE_ROOT";

    public static bool IsHandoff(string[] args, SelfUpdateStorage? storage = null)
    {
        return TryGetHandoff(args, storage, out _, out _);
    }

    public static bool TrySignal(string[] args, SelfUpdateStorage? storage = null)
    {
        if (!TryGetHandoff(args, storage, out string token, out string path))
        {
            return false;
        }
        try
        {
            File.WriteAllText(path, token);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryGetHandoff(string[] args, SelfUpdateStorage? storage, out string token, out string fullPath)
    {
        token = "";
        fullPath = "";
        string? rawToken = null;
        string? rawPath = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (i + 1 < args.Length && args[i].Equals("--update-ready", StringComparison.OrdinalIgnoreCase)) rawToken = args[++i];
            else if (i + 1 < args.Length && args[i].Equals("--update-ready-file", StringComparison.OrdinalIgnoreCase)) rawPath = args[++i];
        }
        if (string.IsNullOrWhiteSpace(rawToken) || !Guid.TryParseExact(rawToken, "N", out _) || string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }
        SelfUpdateStorage root = ResolveStorage(storage);
        if (!root.IsStrictUpdateFile(rawPath) || InstallerPathSafety.HasReparsePointInExistingPath(Path.GetDirectoryName(rawPath)))
        {
            return false;
        }
        token = rawToken;
        fullPath = Path.GetFullPath(rawPath);
        return true;
    }

    private static SelfUpdateStorage ResolveStorage(SelfUpdateStorage? storage)
    {
        if (storage is not null)
        {
            return storage;
        }
        string? inheritedRoot = Environment.GetEnvironmentVariable(RootEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(inheritedRoot))
        {
            string trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(inheritedRoot));
            if (string.Equals(Path.GetFileName(trimmed), SelfUpdateStorage.DirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                return new SelfUpdateStorage(trimmed);
            }
        }
        return new SelfUpdateStorage();
    }
}
