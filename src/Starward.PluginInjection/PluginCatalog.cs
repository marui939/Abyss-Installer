using System.Buffers.Binary;

namespace Starward.PluginInjection;

public static class PluginCatalog
{
    public const string MainFolderName = "FuFuPlugin";
    public const string MainDllName = "FufuLauncher.UnlockerIsland.dll";
    public const string DisabledSuffix = ".disabled";

    public static string DefaultRootPath => PluginLocation.DefaultRootPath;

    public static string ResolveRootPath(string? configuredPath)
    {
        return string.IsNullOrWhiteSpace(configuredPath)
            ? PluginLocation.ResolveConfiguredRootPath()
            : Path.GetFullPath(configuredPath.Trim());
    }

    public static PluginCatalogResult Scan(string? configuredPath, PluginTrustManifest? trustManifest = null, PluginTrustOverrideManifest? trustOverrides = null)
    {
        trustOverrides ??= PluginTrustOverrideStore.LoadDefault();
        string root;
        try
        {
            root = ResolveRootPath(configuredPath);
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            {
                return new PluginCatalogResult { RootPath = root, Error = "插件目录不能是 junction 或符号链接，请使用普通目录。" };
            }
        }
        catch (Exception ex)
        {
            return new PluginCatalogResult { RootPath = configuredPath ?? DefaultRootPath, Error = $"插件目录路径无效：{ex.Message}" };
        }
        if (!Directory.Exists(root))
        {
            return new PluginCatalogResult { RootPath = root, Error = $"找不到插件目录：{root}" };
        }

        var plugins = new List<InstalledPlugin>();
        foreach (string configPath in EnumerateConfigFiles(root).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            InstalledPlugin plugin = ReadPlugin(configPath);
            if (plugin.Sha256 is not null)
            {
                PluginTrustCheck trust = PluginTrust.Check(root, plugin, trustManifest, trustOverrides);
                plugin.IsTrusted = trust.IsTrusted;
                plugin.IsManifestTrusted = trust.IsManifestTrusted;
                plugin.IsUserTrusted = trust.IsUserTrusted;
                plugin.IsDefaultTrusted = trust.IsDefaultTrusted;
                plugin.TrustSource = trust.Source;
                plugin.TrustError = trust.Error;
            }
            plugins.Add(plugin);
        }
        plugins = plugins.OrderByDescending(x => x.IsMain).ThenBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        string? error = plugins.Count == 0 ? "插件目录中没有找到 config.ini。" : null;
        return new PluginCatalogResult { RootPath = root, Error = error, Plugins = plugins };
    }

    public static PluginLaunchPlan BuildLaunchPlan(string? configuredPath)
    {
        return BuildLaunchPlan(configuredPath, PluginTrust.Load(PluginTrust.DefaultManifestPath), requireTrust: true, PluginTrustOverrideStore.LoadDefault());
    }

    public static PluginLaunchPlan BuildLaunchPlan(string? configuredPath, PluginTrustManifest? trustManifest, bool requireTrust, PluginTrustOverrideManifest? trustOverrides = null)
    {
        string root;
        try
        {
            root = ResolveRootPath(configuredPath);
        }
        catch (Exception ex)
        {
            return new PluginLaunchPlan { Error = $"插件目录路径无效：{ex.Message}" };
        }
        if (requireTrust && trustOverrides is null)
        {
            trustOverrides = PluginTrustOverrideStore.LoadDefault();
        }
        PluginCatalogResult catalog = Scan(root, requireTrust ? trustManifest : null, trustOverrides);
        if (catalog.Error is not null)
        {
            return new PluginLaunchPlan { Error = catalog.Error };
        }
        InstalledPlugin? main = catalog.MainPlugin;
        if (main is null)
        {
            return new PluginLaunchPlan { Error = $"缺少主插件 {MainFolderName}\\{MainDllName}。" };
        }
        if (!main.IsEnabled)
        {
            return new PluginLaunchPlan { Error = "主插件文件不存在，无法注入。" };
        }
        if (!main.IsValid)
        {
            return new PluginLaunchPlan { Error = $"主插件不可用：{main.Error}" };
        }
        foreach (InstalledPlugin plugin in catalog.Plugins.Where(x => x.IsEnabled))
        {
            if (!plugin.IsValid || string.IsNullOrWhiteSpace(plugin.ActiveDllPath) || string.IsNullOrWhiteSpace(plugin.Sha256))
            {
                return new PluginLaunchPlan { Error = $"插件“{plugin.DisplayName}”不可用：{plugin.Error ?? "入口文件缺失"}" };
            }
            if (requireTrust && !plugin.IsTrusted)
            {
                return new PluginLaunchPlan { Error = plugin.TrustError ?? $"插件“{plugin.DisplayName}”未受信任。" };
            }
        }
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var enabled = new List<InstalledPlugin>();
        foreach (InstalledPlugin plugin in catalog.Plugins.Where(x => x.IsEnabled).OrderByDescending(x => x.IsMain).ThenBy(x => x.FolderName, StringComparer.OrdinalIgnoreCase))
        {
            string moduleName = Path.GetFileName(plugin.ActiveDllPath!);
            if (!seenNames.Add(moduleName))
            {
                return new PluginLaunchPlan { Error = $"检测到重复的插件模块名 {moduleName}，已停止注入以避免加载错 DLL。" };
            }
            enabled.Add(plugin);
        }
        return new PluginLaunchPlan
        {
            Success = true,
            DllPaths = enabled.Select(x => x.ActiveDllPath!).ToList(),
            Entries = enabled.Select(x => new PluginLoadEntry(x.FolderName, x.DisplayName, x.ActiveDllPath!, x.Sha256!)).ToList(),
        };
    }

    public static PluginOperationResult SetTrusted(string rootPath, InstalledPlugin plugin, bool trusted, string? overrideStorePath = null)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        if (!plugin.IsValid || string.IsNullOrWhiteSpace(plugin.Sha256))
        {
            return new PluginOperationResult(false, "插件入口文件不可用，无法修改信任状态。");
        }
        return PluginTrustOverrideStore.SetTrusted(rootPath, plugin, trusted, overrideStorePath);
    }

    public static PluginOperationResult SetEnabled(InstalledPlugin plugin, bool enabled)
    {
        try
        {
            string directory = Path.GetFullPath(plugin.DirectoryPath);
            if (!IsSafeFileName(plugin.DeclaredFileName))
            {
                return new PluginOperationResult(false, "插件入口文件名无效。");
            }
            string active = Path.GetFullPath(Path.Combine(directory, plugin.DeclaredFileName));
            if (!active.StartsWith(directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return new PluginOperationResult(false, "插件入口文件不在插件目录内。");
            }
            string disabled = plugin.DisabledDllPath ?? active + DisabledSuffix;
            if (enabled)
            {
                if (File.Exists(active))
                {
                    return new PluginOperationResult(true);
                }
                if (!File.Exists(disabled))
                {
                    return new PluginOperationResult(false, "已启用的插件文件不存在。");
                }
                File.Move(disabled, active);
                return new PluginOperationResult(true);
            }
            if (!File.Exists(active))
            {
                return File.Exists(disabled)
                    ? new PluginOperationResult(true)
                    : new PluginOperationResult(false, "插件文件不存在。");
            }
            if (File.Exists(disabled))
            {
                return new PluginOperationResult(false, "同时存在启用和禁用版本的文件，请先在插件目录中处理重复文件。");
            }
            File.Move(active, disabled);
            return new PluginOperationResult(true);
        }
        catch (Exception ex)
        {
            return new PluginOperationResult(false, $"修改插件状态失败：{ex.Message}");
        }
    }

    private static InstalledPlugin ReadPlugin(string configPath)
    {
        string directory = Path.GetDirectoryName(configPath)!;
        string folderName = Path.GetFileName(directory);
        try
        {
            PluginConfigDocument document = PluginConfigDocument.Load(configPath);
            string? declared = document.GetGeneral("File")?.Trim();
            string? error = null;
            string? activePath = null, disabledPath = null;
            string? sha256 = null;
            bool isMain = false;
            bool isEnabled = false, isValid = false;

            if (string.IsNullOrWhiteSpace(declared))
            {
                error = "config.ini 的 [General] 缺少 File。";
            }
            else if (!IsSafeFileName(declared))
            {
                error = "config.ini 的 File 必须是插件目录内的纯文件名。";
            }
            else
            {
                activePath = Path.GetFullPath(Path.Combine(directory, declared));
                string[] disabledCandidates =
                [
                    activePath + DisabledSuffix,
                    Path.Combine(directory, Path.GetFileNameWithoutExtension(declared) + ".disabled"),
                ];
                string[] existingDisabled = disabledCandidates.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                disabledPath = existingDisabled.FirstOrDefault() ?? disabledCandidates[0];
                isMain = folderName.Equals(MainFolderName, StringComparison.OrdinalIgnoreCase)
                    && declared.Equals(MainDllName, StringComparison.OrdinalIgnoreCase);
                bool hasActive = File.Exists(activePath);
                isEnabled = hasActive;
                string? entry = hasActive ? activePath : existingDisabled.FirstOrDefault();
                if (entry is null)
                {
                    error = $"找不到入口文件 {declared} 或停用版本（{Path.GetFileName(disabledCandidates[0])} / {Path.GetFileName(disabledCandidates[1])}）。";
                }
                else if (!hasActive && existingDisabled.Length > 1)
                {
                    error = "同时存在两种命名的停用文件，请先在插件目录中处理重复文件。";
                }
                else if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                {
                    error = $"入口文件 {Path.GetFileName(entry)} 是符号链接或重解析点，拒绝加载。";
                }
                else if (!IsX64Pe(entry))
                {
                    error = $"入口文件 {Path.GetFileName(entry)} 不是有效的 x64 DLL。";
                }
                else
                {
                    sha256 = PluginTrust.ComputeSha256(entry);
                    isValid = true;
                }
            }

            return new InstalledPlugin
            {
                FolderName = folderName,
                DisplayName = document.GetGeneral("Name")?.Trim() is { Length: > 0 } name ? name : folderName,
                Description = document.GetGeneral("Description")?.Trim(),
                Developer = document.GetGeneral("Developer")?.Trim(),
                Version = document.GetGeneral("Version")?.Trim(),
                GameVersion = document.GetGeneral("GameVersion")?.Trim(),
                DirectoryPath = directory,
                ConfigPath = configPath,
                DeclaredFileName = declared ?? string.Empty,
                ActiveDllPath = activePath,
                DisabledDllPath = disabledPath,
                IsMain = isMain,
                IsEnabled = isEnabled,
                IsValid = isValid,
                Sha256 = sha256,
                Error = error,
                Options = document.Options,
            };
        }
        catch (Exception ex)
        {
            return new InstalledPlugin
            {
                FolderName = folderName,
                DisplayName = folderName,
                DirectoryPath = directory,
                ConfigPath = configPath,
                DeclaredFileName = string.Empty,
                Error = ex.Message,
            };
        }
    }

    private static IEnumerable<string> EnumerateConfigFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            string directory = pending.Pop();
            IEnumerable<string> files;
            IEnumerable<string> subdirectories;
            try
            {
                files = Directory.EnumerateFiles(directory).Where(x => Path.GetFileName(x).Equals("config.ini", StringComparison.OrdinalIgnoreCase));
                subdirectories = Directory.EnumerateDirectories(directory);
            }
            catch
            {
                continue;
            }
            foreach (string file in files)
            {
                yield return file;
            }
            foreach (string subdirectory in subdirectories)
            {
                try
                {
                    if ((File.GetAttributes(subdirectory) & FileAttributes.ReparsePoint) == 0)
                    {
                        pending.Push(subdirectory);
                    }
                }
                catch { }
            }
        }
    }

    private static bool IsSafeFileName(string fileName)
    {
        return !string.IsNullOrWhiteSpace(fileName)
            && Path.GetFileName(fileName) == fileName
            && fileName is not "." and not ".."
            && !fileName.Contains(':')
            && !fileName.Contains('/')
            && !fileName.Contains('\\')
            && fileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    private static bool IsX64Pe(string path)
    {
        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[8];
            if (stream.Length < 0x40 || stream.Read(header[..2]) != 2 || header[0] != 'M' || header[1] != 'Z')
            {
                return false;
            }
            stream.Position = 0x3c;
            if (stream.Read(header[..4]) != 4)
            {
                return false;
            }
            int peOffset = BinaryPrimitives.ReadInt32LittleEndian(header[..4]);
            if (peOffset <= 0 || peOffset > stream.Length - 6)
            {
                return false;
            }
            stream.Position = peOffset;
            if (stream.Read(header) != 8 || header[0] != 'P' || header[1] != 'E' || header[2] != 0 || header[3] != 0)
            {
                return false;
            }
            return BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(4, 2)) == 0x8664;
        }
        catch
        {
            return false;
        }
    }
}
