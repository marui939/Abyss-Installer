using System.Diagnostics;
using System.Security.Cryptography;

namespace Starward.PluginInjection.Installer;

public sealed class StarwardUninstallResult
{
    public int RestoredFiles { get; init; }
    public IReadOnlyList<string> RemovedFiles { get; init; } = [];
    public string? SafetyBackupDirectory { get; init; }
    public bool AlreadyOriginal { get; init; }
}

public sealed class StarwardUninstallHooks
{
    public Action<string>? AfterApplyRestore { get; init; }

    public Action<string>? BeforeRollbackRestore { get; init; }
}

public sealed class StarwardUninstallOptions
{
    public string? WorkRoot { get; init; }

    public StarwardUninstallHooks Hooks { get; init; } = new();
}

public static class StarwardInjectionMaintenance
{
    public static string WorkRoot => InstallerWorkspace.Root;

    private static string LegacyWorkRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Starward", "plugin-injection-installer");

    public static string SnapshotDirectory => Path.Combine(WorkRoot, "uninstall-originals");

    public static bool CanDirectUninstall(LauncherInjectionState state) => state == LauncherInjectionState.Current;

    public static LauncherInjectionState Inspect(string installDirectory, PayloadManifest expected)
    {
        try
        {
            if (!Directory.Exists(installDirectory) || !File.Exists(Path.Combine(installDirectory, "Starward.exe")))
            {
                return LauncherInjectionState.Unknown;
            }
            if (!File.Exists(Path.Combine(installDirectory, "Starward.PluginInjection.dll")))
            {
                return LauncherInjectionState.NotInjected;
            }
            List<InstalledFileComparison> files = PayloadInspector.Inspect(installDirectory, expected);
            return files.All(x => x.State == InstalledFileState.Match) ? LauncherInjectionState.Current : LauncherInjectionState.Outdated;
        }
        catch (Exception)
        {
            return LauncherInjectionState.Unknown;
        }
    }

    public static bool PreserveOriginalSnapshot(PayloadManifest deltaManifest, PayloadManifest officialManifest)
    {
        try
        {
            InstallerWorkspace.EnsureRoot();
        }
        catch (Exception)
        {
            return false;
        }
        return PreserveOriginalSnapshot(deltaManifest, officialManifest, WorkRoot, SnapshotDirectory);
    }

    private static bool PreserveOriginalSnapshot(PayloadManifest deltaManifest, PayloadManifest officialManifest, string workRoot, string snapshotDirectory)
    {
        try
        {
            var required = RequiredOriginals(deltaManifest, officialManifest);
            if (required.Count == 0)
            {
                return false;
            }
            Directory.CreateDirectory(workRoot);
            Directory.CreateDirectory(snapshotDirectory);
            var candidates = new List<string>();
            foreach (string root in new[] { workRoot, LegacyWorkRoot })
            {
                string backups = Path.Combine(root, "backups");
                if (Directory.Exists(backups))
                {
                    candidates.AddRange(Directory.GetDirectories(backups).OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase));
                }
            }
            string legacySnapshot = Path.Combine(LegacyWorkRoot, "uninstall-originals");
            foreach ((string relative, string hash) in required)
            {
                string destination = Path.Combine(snapshotDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(destination) && HashFile(destination) == hash)
                {
                    continue;
                }
                var sources = new List<string> { Path.Combine(legacySnapshot, relative.Replace('/', Path.DirectorySeparatorChar)) };
                sources.AddRange(candidates.Select(backup => Path.Combine(backup, relative.Replace('/', Path.DirectorySeparatorChar))));
                foreach (string source in sources)
                {
                    if (File.Exists(source) && HashFile(source) == hash)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        string temp = $"{destination}.{Guid.NewGuid():N}.tmp";
                        File.Copy(source, temp, overwrite: true);
                        if (HashFile(temp) != hash)
                        {
                            File.Delete(temp);
                            continue;
                        }
                        File.Move(temp, destination, overwrite: true);
                        break;
                    }
                }
            }
            return required.All(x => File.Exists(Path.Combine(snapshotDirectory, x.Relative.Replace('/', Path.DirectorySeparatorChar))) && HashFile(Path.Combine(snapshotDirectory, x.Relative.Replace('/', Path.DirectorySeparatorChar))) == x.Hash);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static StarwardUninstallResult Uninstall(string installDirectory, PayloadManifest deltaManifest, PayloadManifest officialManifest, PayloadManifest expectedManifest, Action<int, string>? report = null, StarwardUninstallOptions? options = null)
    {
        bool useDefaultWorkRoot = string.IsNullOrWhiteSpace(options?.WorkRoot);
        string workRoot = useDefaultWorkRoot ? WorkRoot : Path.GetFullPath(options!.WorkRoot!);
        StarwardUninstallHooks hooks = options?.Hooks ?? new StarwardUninstallHooks();
        string target = Path.GetFullPath(installDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        InstallerPathSafety.EnsureNoReparsePoints(target);
        if (!File.Exists(Path.Combine(target, "Starward.exe")))
        {
            throw new InstallerException(InstallFailureKind.IncompleteInstallation, "找不到 Starward.exe，无法卸载注入。");
        }
        if (!File.Exists(Path.Combine(target, "Starward.PluginInjection.dll")))
        {
            throw new InstallerException(InstallFailureKind.IncompatibleBase, "Starward 当前未检测到插件注入组件，无需卸载。");
        }
        var deltaHashes = deltaManifest.Files.ToDictionary(x => x.Path, x => x.Sha256, StringComparer.OrdinalIgnoreCase);
        var officialHashes = officialManifest.Files.ToDictionary(x => x.Path, x => x.Sha256, StringComparer.OrdinalIgnoreCase);
        var required = RequiredOriginals(deltaManifest, officialManifest);
        var restoreNeeded = new List<(string Relative, string Hash)>();
        var unknown = new List<string>();
        foreach ((string relative, string originalHash) in required)
        {
            string destination = Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(destination))
            {
                unknown.Add(relative);
                continue;
            }
            string currentHash = HashFile(destination);
            if (string.Equals(currentHash, originalHash, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (deltaHashes.TryGetValue(relative, out string? injectedHash)
                && string.Equals(currentHash, injectedHash, StringComparison.OrdinalIgnoreCase))
            {
                restoreNeeded.Add((relative, originalHash));
                continue;
            }
            unknown.Add(relative);
        }
        if (unknown.Count > 0)
        {
            throw new InstallerException(
                InstallFailureKind.IncompatibleBase,
                $"检测到未知、已更新或被修改的 Starward 文件，已拒绝卸载并保持原样：{string.Join("、", unknown.Take(3))}{(unknown.Count > 3 ? " 等" : "")}。请重新安装官方 Starward 0.19.6。");
        }
        var removableAdded = new List<PayloadFileEntry>();
        foreach (PayloadFileEntry entry in expectedManifest.Files.Where(x => !officialHashes.ContainsKey(x.Path)))
        {
            string path = Path.Combine(target, entry.Path.Replace('/', Path.DirectorySeparatorChar));
            // 注入新增文件不属于官方基线；旧版残留即使哈希不再等于当前版本，也应在安全备份后移除。
            if (File.Exists(path))
            {
                removableAdded.Add(entry);
            }
        }
        string extraPdb = Path.Combine(target, "Starward.PluginInjection.pdb");
        bool hasExtraPdb = File.Exists(extraPdb);
        if (restoreNeeded.Count == 0 && removableAdded.Count == 0 && !hasExtraPdb)
        {
            report?.Invoke(100, "Starward 官方文件已处于原始状态。");
            return new StarwardUninstallResult { AlreadyOriginal = true };
        }
        if (useDefaultWorkRoot)
        {
            InstallerWorkspace.EnsureRoot();
        }
        else
        {
            Directory.CreateDirectory(workRoot);
        }
        string snapshotDirectory = Path.Combine(workRoot, "uninstall-originals");
        var sources = new List<(string Relative, string Source, string Hash)>();
        if (restoreNeeded.Count > 0)
        {
            PreserveOriginalSnapshot(deltaManifest, officialManifest, workRoot, snapshotDirectory);
            foreach ((string relative, string hash) in restoreNeeded)
            {
                string snap = Path.Combine(snapshotDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
                string? source = File.Exists(snap) && HashFile(snap) == hash ? snap : FindOriginalInBackups(relative, hash, workRoot);
                if (source is null)
                {
                    throw new InstallerException(InstallFailureKind.IncompatibleBase, $"缺少可验证的官方原始文件备份：{relative}。无法安全还原 Starward，请重新安装官方 Starward 0.19.6。");
                }
                sources.Add((relative, source, hash));
            }
        }
        report?.Invoke(20, "正在备份当前增强组件以便回滚…");
        string safetyRoot = Path.Combine(workRoot, "uninstall-backups", $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}");
        Directory.CreateDirectory(safetyRoot);
        var applied = new List<string>();
        var removed = new List<string>();
        try
        {
            foreach ((string relative, string source, string hash) in sources)
            {
                string destination = Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar));
                string safety = Path.Combine(safetyRoot, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(safety)!);
                if (File.Exists(destination))
                {
                    File.Copy(destination, safety, overwrite: true);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                string temp = $"{destination}.{Guid.NewGuid():N}.abyss-uninstall.tmp";
                try
                {
                    File.Copy(source, temp, overwrite: false);
                    if (!string.Equals(HashFile(temp), hash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException($"还原暂存文件校验失败：{relative}");
                    }
                    File.Move(temp, destination, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                }
                applied.Add(relative);
                hooks.AfterApplyRestore?.Invoke(relative);
            }
            report?.Invoke(75, "正在移除仅由注入添加的组件…");
            foreach (PayloadFileEntry entry in removableAdded)
            {
                string relative = entry.Path;
                string path = Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar));
                string safety = Path.Combine(safetyRoot, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(safety)!);
                File.Copy(path, safety, overwrite: true);
                File.Delete(path);
                removed.Add(relative);
            }
            if (hasExtraPdb)
            {
                File.Copy(extraPdb, Path.Combine(safetyRoot, Path.GetFileName(extraPdb)), overwrite: true);
                File.Delete(extraPdb);
                removed.Add(Path.GetFileName(extraPdb));
            }
            foreach ((string relative, _, string hash) in sources)
            {
                string installed = Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(installed) || HashFile(installed) != hash)
                {
                    throw new IOException($"还原校验失败：{relative}");
                }
            }
            report?.Invoke(100, "Starward 注入已卸载并恢复官方文件。");
            return new StarwardUninstallResult { RestoredFiles = sources.Count, RemovedFiles = removed, SafetyBackupDirectory = safetyRoot };
        }
        catch (Exception ex)
        {
            var rollbackErrors = new List<string>();
            foreach (string relative in applied)
            {
                try
                {
                    hooks.BeforeRollbackRestore?.Invoke(relative);
                    string? error = RestoreFromSafety(safetyRoot, target, relative);
                    if (error is not null)
                    {
                        rollbackErrors.Add($"恢复 {relative} 失败：{error}");
                    }
                }
                catch (Exception rollbackException)
                {
                    rollbackErrors.Add($"恢复 {relative} 失败：{rollbackException.Message}");
                }
            }
            foreach (string relative in removed)
            {
                string? error = RestoreFromSafety(safetyRoot, target, relative);
                if (error is not null)
                {
                    rollbackErrors.Add($"还原已删除文件 {relative} 失败：{error}");
                }
            }
            if (rollbackErrors.Count > 0)
            {
                string detail = string.Join("；", rollbackErrors.Take(3));
                if (rollbackErrors.Count > 3)
                {
                    detail += $"；另有 {rollbackErrors.Count - 3} 项回滚失败";
                }
                throw new InstallerException(
                    InstallFailureKind.RollbackFailed,
                    $"卸载 Starward 注入失败：{ex.Message}；自动回滚未完整完成：{detail}。可恢复备份保留在 {safetyRoot}，请重新安装官方 Starward 0.19.6。",
                    ex)
                {
                    RolledBack = false,
                    BackupDirectory = safetyRoot,
                    LogPath = (ex as InstallerException)?.LogPath,
                };
            }
            if (ex is InstallerException installerException)
            {
                installerException.BackupDirectory ??= safetyRoot;
                installerException.RolledBack = true;
                throw;
            }
            throw new InstallerException(InstallFailureKind.Unknown, $"卸载 Starward 注入失败，已完整回滚到卸载前状态：{ex.Message}", ex)
            {
                BackupDirectory = safetyRoot,
            };
        }
    }

    private static string? RestoreFromSafety(string safetyRoot, string target, string relative)
    {
        string? temp = null;
        try
        {
            string safety = Path.Combine(safetyRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(safety))
            {
                return "安全备份不存在";
            }
            string expectedHash = HashFile(safety);
            string destination = Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            temp = $"{destination}.{Guid.NewGuid():N}.abyss-rollback.tmp";
            File.Copy(safety, temp, overwrite: false);
            if (!string.Equals(HashFile(temp), expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                return "回滚暂存文件校验失败";
            }
            File.Move(temp, destination, overwrite: true);
            temp = null;
            if (!File.Exists(destination) || !string.Equals(HashFile(destination), expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                return "回滚后的目标文件校验失败";
            }
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
        finally
        {
            if (temp is not null)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }
    }

    private static string? FindOriginalInBackups(string relative, string hash, string workRoot)
    {
        foreach (string root in new[] { workRoot, LegacyWorkRoot })
        {
            string backups = Path.Combine(root, "backups");
            if (!Directory.Exists(backups))
            {
                continue;
            }
            foreach (string dir in Directory.GetDirectories(backups).OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                string candidate = Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(candidate) && HashFile(candidate) == hash)
                {
                    return candidate;
                }
            }
        }
        return null;
    }

    private static List<(string Relative, string Hash)> RequiredOriginals(PayloadManifest deltaManifest, PayloadManifest officialManifest)
    {
        var official = officialManifest.Files.ToDictionary(x => x.Path, x => x.Sha256.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase);
        return deltaManifest.Files.Where(x => official.ContainsKey(x.Path)).Select(x => (x.Path, official[x.Path])).ToList();
    }

    private static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
}

public static class MiHoYoInjectionMaintenance
{
    public static bool RestoreOriginal(string installDirectory, byte[] patchData)
    {
        string originalHash = MiHoYoLauncherInstaller.GetOriginalSha256(patchData);
        string target = PayloadPath.ToFullPath(Path.GetFullPath(installDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), "1.20.1.392/resources/feapp.dat");
        if (!File.Exists(target))
        {
            throw new InstallerException(InstallFailureKind.MiHoYoPatchFailed, "找不到米哈游启动器界面资源，无法卸载注入。");
        }
        string currentHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(target))).ToLowerInvariant();
        if (currentHash == originalHash)
        {
            return false;
        }
        string targetHash = MiHoYoLauncherInstaller.GetTargetSha256(patchData);
        if (!string.Equals(currentHash, targetHash, StringComparison.OrdinalIgnoreCase))
        {
            // 仅允许本安装器写入的旧版增强界面；未知内容或官方更新后的资源不得被旧备份覆盖。
            if (MiHoYoLauncherInstaller.InspectState(installDirectory, patchData) != LauncherInjectionState.Outdated)
            {
                throw new InstallerException(
                    InstallFailureKind.IncompatibleBase,
                    "当前米哈游启动器界面资源不是本安装器写入的已知版本，可能已被官方更新或修复。为避免降级覆盖，已拒绝还原并保持原样。");
            }
        }
        var backupRoots = new[]
        {
            Path.Combine(InstallerWorkspace.Root, "backups"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AbyssLauncher", "installer", "backups"),
        };
        string? source = null;
        foreach (string backups in backupRoots)
        {
            if (source is not null)
            {
                break;
            }
            if (!Directory.Exists(backups))
            {
                continue;
            }
            foreach (string dir in Directory.GetDirectories(backups).OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                string candidate = Path.Combine(dir, "feapp.dat");
                if (File.Exists(candidate))
                {
                    string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(candidate))).ToLowerInvariant();
                    if (hash == originalHash)
                    {
                        source = candidate;
                        break;
                    }
                }
            }
        }
        if (source is null)
        {
            throw new InstallerException(InstallFailureKind.MiHoYoPatchFailed, "找不到可验证的米哈游启动器原始界面资源备份。请使用官方启动器的修复功能恢复原始资源。");
        }
        string temp = $"{target}.{Guid.NewGuid():N}.abyss-uninstall.tmp";
        try
        {
            using (FileStream input = new(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (FileStream output = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            if (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(temp))).ToLowerInvariant() != originalHash)
            {
                throw new IOException("原始界面资源备份校验失败。");
            }
            string latestHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(target))).ToLowerInvariant();
            if (!string.Equals(latestHash, currentHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InstallerException(InstallFailureKind.MiHoYoPatchFailed, "米哈游界面资源在校验后被修改，已取消还原并保持原样。");
            }
            File.Move(temp, target, overwrite: true);
            return true;
        }
        catch (InstallerException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InstallerException(InstallFailureKind.MiHoYoPatchFailed, $"还原米哈游启动器原始界面资源失败：{ex.Message}", ex);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
