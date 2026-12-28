using System.Buffers.Binary;

namespace Starward.PluginInjection;

public static class PluginCatalog
{
    public const string MainFolderName = "FuFuPlugin";
    public const string MainDllName = "FufuLauncher.UnlockerIsland.dll";
    public const string LightweightFolderName = "YuanShen-UnlockerLite";
    public const string LightweightDllName = "YuanShen-UnlockerLite.dll";
    public const string LightweightDisplayName = "FufuLauncher-Plugin";
    public const string DisabledSuffix = ".disabled";

    private static readonly IReadOnlyDictionary<string, string> LightweightOptionDisplayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Fps"] = "帧率解锁",
        ["TargetFps"] = "目标帧率",
        ["FpsGetterClamp"] = "帧率读取钳制",
        ["FpsBackgroundLimit"] = "后台限帧",
        ["Fov"] = "视场角解锁",
        ["TargetFov"] = "目标视场角",
        ["FovRecover"] = "呼出鼠标时恢复视场角",
        ["TeamProgress"] = "移除配队读条",
    };

    public static string DefaultRootPath => PluginLocation.DefaultRootPath;

    public static string ResolveRootPath(string? configuredPath)
    {
        return string.IsNullOrWhiteSpace(configuredPath)
            ? PluginLocation.ResolveConfiguredRootPath()
            : Path.GetFullPath(configuredPath.Trim());
    }

    public static PluginCatalogResult Scan(string? configuredPath, PluginTrustManifest? trustManifest = null, PluginTrustOverrideManifest? trustOverrides = null, string? gameVersion = null, bool ignoreGameVersionRestriction = false)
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
            plugin.GameVersionStatus = PluginGameVersionGuard.Evaluate(plugin.GameVersion, gameVersion, ignoreGameVersionRestriction);
            plugins.Add(plugin);
        }
        plugins = plugins.OrderByDescending(x => x.IsMain).ThenBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        string? error = plugins.Count == 0 ? "插件目录中没有找到 config.ini。" : null;
        return new PluginCatalogResult { RootPath = root, Error = error, Plugins = plugins, IgnoreGameVersionRestriction = ignoreGameVersionRestriction };
    }

    public static PluginLaunchPlan BuildLaunchPlan(string? configuredPath, string? gameVersion = null, bool ignoreGameVersionRestriction = false)
    {
        return BuildLaunchPlan(configuredPath, PluginTrust.Load(PluginTrust.DefaultManifestPath), requireTrust: true, PluginTrustOverrideStore.LoadDefault(), gameVersion, ignoreGameVersionRestriction);
    }

    public static PluginLaunchPlan BuildLaunchPlan(string? configuredPath, PluginTrustManifest? trustManifest, bool requireTrust, PluginTrustOverrideManifest? trustOverrides = null, string? gameVersion = null, bool ignoreGameVersionRestriction = false)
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
        PluginCatalogResult catalog = Scan(root, requireTrust ? trustManifest : null, trustOverrides, gameVersion, ignoreGameVersionRestriction);
        if (catalog.Error is not null)
        {
            return new PluginLaunchPlan { Error = catalog.Error };
        }

        bool IsVersionBlocked(InstalledPlugin plugin) => !string.IsNullOrWhiteSpace(gameVersion) && PluginGameVersionGuard.Evaluate(plugin.GameVersion, gameVersion, ignoreGameVersionRestriction).IsBlocked;

        InstalledPlugin? main = catalog.MainPlugin;
        bool usingLightweight = false;
        if (main is null)
        {
            return new PluginLaunchPlan { Error = $"缺少主插件 {MainFolderName}\\{MainDllName}。" };
        }
        if (IsVersionBlocked(main))
        {
            PluginGameVersionStatus mainStatus = PluginGameVersionGuard.Evaluate(main.GameVersion, gameVersion, ignoreGameVersionRestriction);
            InstalledPlugin? light = catalog.LightweightPlugin;
            if (light is null)
            {
                return new PluginLaunchPlan { Error = $"主插件不支持当前游戏版本：{mainStatus.BlockMessage} 未找到可用的轻量版插件 {LightweightFolderName}。" };
            }
            if (IsVersionBlocked(light))
            {
                return new PluginLaunchPlan { Error = $"轻量版插件也不支持当前游戏版本：{PluginGameVersionGuard.Evaluate(light.GameVersion, gameVersion, ignoreGameVersionRestriction).BlockMessage}" };
            }
            if (!light.IsEnabled)
            {
                return new PluginLaunchPlan { Error = $"主插件不支持当前游戏版本（{mainStatus.BlockMessage}）。轻量版插件未启用：{LightweightFolderName}。" };
            }
            if (!light.IsValid)
            {
                return new PluginLaunchPlan { Error = $"轻量版插件不可用：{light.Error}" };
            }
            main = light;
            usingLightweight = true;
        }
        else if (!main.IsEnabled)
        {
            return new PluginLaunchPlan { Error = "主插件文件不存在，无法注入。" };
        }
        else if (!main.IsValid)
        {
            return new PluginLaunchPlan { Error = $"主插件不可用：{main.Error}" };
        }
        foreach (InstalledPlugin plugin in catalog.Plugins.Where(x => x.IsEnabled && !IsVersionBlocked(x) && (usingLightweight || !x.IsLightweight)))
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
        foreach (InstalledPlugin plugin in catalog.Plugins.Where(x => x.IsEnabled && !IsVersionBlocked(x) && (usingLightweight || !x.IsLightweight)).OrderByDescending(x => x.IsMain).ThenBy(x => x.FolderName, StringComparer.OrdinalIgnoreCase))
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

    /// <summary>
    /// 返回当前游戏版本下被版本规则阻断的已启用插件。只做检测，不修改任何插件文件。
    /// </summary>
    public static IReadOnlyList<InstalledPlugin> GetGameVersionBlocked(string? configuredPath, string? gameVersion, bool ignoreGameVersionRestriction = false)
    {
        var blocked = new List<InstalledPlugin>();
        if (string.IsNullOrWhiteSpace(gameVersion))
        {
            return blocked;
        }
        PluginCatalogResult catalog = Scan(configuredPath, gameVersion: gameVersion, ignoreGameVersionRestriction: ignoreGameVersionRestriction);
        if (catalog.Error is not null)
        {
            return blocked;
        }
        foreach (InstalledPlugin plugin in catalog.Plugins.Where(x => x.IsEnabled))
        {
            if (PluginGameVersionGuard.Evaluate(plugin.GameVersion, gameVersion, ignoreGameVersionRestriction).IsBlocked)
            {
                blocked.Add(plugin);
            }
        }
        return blocked;
    }

    public static PluginOperationResult SetTrusted(string rootPath, InstalledPlugin plugin, bool trusted, string? overrideStorePath = null)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        if (plugin.IsMain || plugin.IsLightweight)
        {
            return new PluginOperationResult(false, "主插件和轻量版插件为内置插件，无需设置信任状态。");
        }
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
            bool isLightweight = false;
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
                isLightweight = folderName.Equals(LightweightFolderName, StringComparison.OrdinalIgnoreCase)
                    && declared.Equals(LightweightDllName, StringComparison.OrdinalIgnoreCase);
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

            string displayName = document.GetGeneral("Name")?.Trim() is { Length: > 0 } name ? name : folderName;
            if (isMain || isLightweight)
            {
                displayName = LightweightDisplayName;
            }
            IReadOnlyList<PluginOption> options = document.Options;
            if (isLightweight)
            {
                options = document.Options.Select(option =>
                    option.DisplayName.Equals(option.Section, StringComparison.OrdinalIgnoreCase)
                    && LightweightOptionDisplayNames.TryGetValue(option.Section, out string? localizedName)
                        ? option with { DisplayName = localizedName }
                        : option).ToList();
            }
            return new InstalledPlugin
            {
                FolderName = folderName,
                DisplayName = displayName,
                Description = document.GetGeneral("Description")?.Trim(),
                Developer = document.GetGeneral("Developer")?.Trim(),
                Version = document.GetGeneral("Version")?.Trim(),
                GameVersion = PluginGameVersionGuard.ReadSupportRule(document) ?? document.GetGeneral("GameVersion")?.Trim(),
                DirectoryPath = directory,
                ConfigPath = configPath,
                DeclaredFileName = declared ?? string.Empty,
                ActiveDllPath = activePath,
                DisabledDllPath = disabledPath,
                IsMain = isMain,
                IsLightweight = isLightweight,
                IsEnabled = isEnabled,
                IsValid = isValid,
                Sha256 = sha256,
                Error = error,
                Options = options,
            };
        }
        catch (Exception ex)
        {
            return new InstalledPlugin
            {
                FolderName = folderName,
                DisplayName = folderName.Equals(LightweightFolderName, StringComparison.OrdinalIgnoreCase) ? LightweightDisplayName : folderName,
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
