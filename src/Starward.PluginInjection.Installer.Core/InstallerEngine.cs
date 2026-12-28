using System.Diagnostics;
using System.IO.Compression;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Starward.PluginInjection.Installer;

public sealed class InstallerEngine
{
    private const int BufferSize = 1024 * 1024;

    private const string ExecutableName = "Starward.exe";

    private const int BackupsToKeep = 3;

    private readonly InstallOptions _options;

    private readonly PayloadPackage? _pluginPayload;

    private readonly string? _pluginDirectory;

    public InstallerEngine(InstallOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Payload);
        if (!options.PluginsOnly && string.IsNullOrWhiteSpace(options.TargetDirectory))
        {
            throw new ArgumentException("安装 Starward 时必须提供安装目录。", nameof(options));
        }
        if ((options.PluginPayload is null) != (options.PluginDirectory is null))
        {
            throw new ArgumentException("插件包与插件安装目录必须同时提供。", nameof(options));
        }
        if (options.PluginDirectory is not null && string.IsNullOrWhiteSpace(options.PluginDirectory))
        {
            throw new ArgumentException("插件安装目录不能为空。", nameof(options));
        }
        _options = options;
        _pluginPayload = options.PluginPayload;
        _pluginDirectory = options.PluginDirectory is null ? null : NormalizeTarget(options.PluginDirectory);
    }

    public static bool HasPendingPluginFiles(string? pluginDirectory, PayloadManifest? pluginManifest)
    {
        if (string.IsNullOrWhiteSpace(pluginDirectory) || pluginManifest is null)
        {
            return false;
        }
        try
        {
            return PlanPlugins(NormalizeTarget(pluginDirectory), pluginManifest).Files.Count > 0;
        }
        catch (Exception ex) when (ex is InstallerException or IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
        {
            return true;
        }
    }

    public InstallResult Run(IProgress<InstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        PayloadManifest deltaManifest = _options.Payload.Manifest;
        PayloadManifest manifest = _options.ExpectedManifest ?? deltaManifest;
        string target = _options.PluginsOnly ? "" : NormalizeTarget(_options.TargetDirectory!);
        string? pluginDirectory = _pluginDirectory;
        if (!_options.PluginsOnly)
        {
            EnsureSafeTarget(target);
        }
        if (pluginDirectory is not null)
        {
            EnsureSafeTarget(pluginDirectory);
        }
        PayloadManifest? pluginManifest = _pluginPayload?.Manifest;
        Func<bool> isRunning = _options.IsStarwardRunning ?? StarwardProcess.IsRunning;

        Report(progress, InstallStage.Checking, 0, _options.PluginsOnly ? "正在检查共享插件目录…" : "正在检查 Starward 安装…");
        if (!_options.PluginsOnly && !File.Exists(Path.Combine(target, ExecutableName)))
        {
            throw new InstallerException(InstallFailureKind.IncompleteInstallation, "未找到 Starward.exe，无法安装插件注入功能。");
        }

        string previousVersion = _options.PluginsOnly ? "" : StarwardLocator.ReadVersion(target) ?? "";
        List<InstalledFileComparison> before = _options.PluginsOnly ? [] : PayloadInspector.Inspect(target, manifest);
        bool appMatches = _options.PluginsOnly || before.All(x => x.State == InstalledFileState.Match);
        bool needAppWork = !appMatches || (_options.ForceReinstall && !_options.PluginsOnly);
        PluginPlan pluginPlan = PlanPlugins(pluginDirectory, pluginManifest);
        List<PluginConfigMigration> pluginMigrations = PlanPluginConfigMigrations(pluginDirectory, _pluginPayload, pluginPlan);
        if (!needAppWork && pluginPlan.Files.Count == 0 && pluginMigrations.Count == 0)
        {
            Report(progress, InstallStage.Completed, 100, "插件注入功能和内置插件均已就位。");
            return new InstallResult
            {
                Outcome = InstallOutcome.AlreadyInstalled,
                TargetDirectory = target,
                PreviousVersion = previousVersion,
                InstalledVersion = manifest.ProductVersion,
                PluginDirectory = pluginDirectory,
                PreservedPlugins = pluginPlan.PreservedFolders,
                Elapsed = stopwatch.Elapsed,
            };
        }

        if (!appMatches && !StarwardVersion.Matches(previousVersion, manifest.ProductVersion) && !_options.AllowVersionChange)
        {
            throw new InstallerException(
                InstallFailureKind.VersionMismatch,
                $"当前安装的 Starward 版本为 {DisplayVersion(previousVersion)}，安装器内置的增强兼容版为 {manifest.ProductVersion}，需要确认后才能替换。");
        }
        if (needAppWork && isRunning())
        {
            throw new InstallerException(InstallFailureKind.StarwardRunning, "Starward 正在运行，请先完全退出 Starward 再安装。");
        }

        string workRoot = _options.WorkRoot ?? InstallerWorkspace.Root;
        if (_options.WorkRoot is null)
        {
            InstallerWorkspace.EnsureRoot();
        }
        workRoot = Path.GetFullPath(workRoot);
        string logsDirectory = Path.Combine(workRoot, "logs");
        string stagingRoot = Path.Combine(workRoot, "staging", Guid.NewGuid().ToString("N"));
        string appStaging = Path.Combine(stagingRoot, "app");
        string pluginStaging = Path.Combine(stagingRoot, "plugins");
        string? backupDirectory = null;
        string? logPath = null;
        StreamWriter? log = null;
        var applied = new List<AppliedFile>();
        InstallStage stage = InstallStage.Checking;

        try
        {
            try
            {
                Directory.CreateDirectory(logsDirectory);
                logPath = Path.Combine(logsDirectory, $"install-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}.log");
                var logStream = new FileStream(logPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.SequentialScan);
                log = new StreamWriter(logStream, new UTF8Encoding(false)) { AutoFlush = true };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                throw new InstallerException(InstallFailureKind.AccessDenied, "无法创建安装器的临时工作目录，请检查磁盘空间和文件夹权限。", ex);
            }

            TryLog(log, $"开始安装：target={(target.Length == 0 ? "(仅共享插件)" : target)}; installedVersion={DisplayVersion(previousVersion)}; payloadVersion={manifest.ProductVersion}; files={manifest.Files.Count}; appCurrent={appMatches}");
            if (pluginDirectory is not null)
            {
                TryLog(log, $"内置插件目标：{pluginDirectory}; 待安装插件={string.Join(",", pluginPlan.InstalledFolders)}; 保留原有={string.Join(",", pluginPlan.PreservedFolders)}; 待写入文件={pluginPlan.Files.Count}; 待迁移配置={pluginMigrations.Count}");
            }

            stage = InstallStage.Extracting;
            if (needAppWork)
            {
                Directory.CreateDirectory(appStaging);
                ExtractPayload(_options.Payload, appStaging, log, progress, cancellationToken, 2, 28, "正在解压安装文件", "Starward 安装包");
            }
            if (_pluginPayload is not null && pluginPlan.Files.Count > 0)
            {
                Directory.CreateDirectory(pluginStaging);
                ExtractPayload(_pluginPayload, pluginStaging, log, progress, cancellationToken, 31, 4, "正在准备内置插件", "内置插件包");
            }

            var deltaPaths = deltaManifest.Files.Select(x => x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var deltaHashes = deltaManifest.Files.ToDictionary(x => x.Path, x => x.Sha256, StringComparer.OrdinalIgnoreCase);
            List<InstalledFileComparison> changed = !needAppWork ? [] : before.Where(x => deltaPaths.Contains(x.Path) && (x.State == InstalledFileState.Different || (x.State == InstalledFileState.Match && _options.ForceReinstall))).ToList();
            List<InstalledFileComparison> added = !needAppWork ? [] : before.Where(x => x.State == InstalledFileState.Missing && deltaPaths.Contains(x.Path)).ToList();
            if (!appMatches && !ReferenceEquals(manifest, deltaManifest))
            {
                InstalledFileComparison? incompatible = before.FirstOrDefault(x => !deltaPaths.Contains(x.Path) && x.State != InstalledFileState.Match);
                if (incompatible is not null)
                {
                    string reason = incompatible.State == InstalledFileState.Missing ? "缺少文件" : "文件内容不一致";
                    throw new InstallerException(
                        InstallFailureKind.IncompatibleBase,
                        $"当前 Starward 不是完整的 {manifest.ProductVersion} 版本，无法用精简增量包安全修复：{incompatible.Path}（{reason}）。请先重新安装官方 Starward {manifest.ProductVersion}。");
                }
            }
            var plan = new List<(string Path, bool Existed, string? BackupSha256, string ExpectedSha256)>(changed.Count + added.Count);
            plan.AddRange(changed.Select(x => (x.Path, true, x.ExistingSha256, deltaHashes[x.Path])));
            plan.AddRange(added.Select(x => (x.Path, false, (string?)null, deltaHashes[x.Path])));
            TryLog(log, $"Starward 需要替换 {changed.Count} 个文件，新增 {added.Count} 个文件，其余 {manifest.Files.Count - plan.Count} 个文件保持不变。");

            stage = InstallStage.BackingUp;
            Report(progress, InstallStage.BackingUp, 36, changed.Count > 0 ? "正在备份原有文件…" : "正在准备安装…");
            if (changed.Count > 0)
            {
                backupDirectory = Path.Combine(workRoot, "backups", $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}");
                BackupFiles(target, changed, backupDirectory, previousVersion, log, progress, cancellationToken);
            }
            if (pluginMigrations.Count > 0 && backupDirectory is null)
            {
                backupDirectory = Path.Combine(workRoot, "backups", $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}");
                Directory.CreateDirectory(backupDirectory);
            }
            if (plan.Count > 0 && isRunning())
            {
                throw new InstallerException(InstallFailureKind.StarwardRunning, "Starward 正在运行，请先完全退出 Starward 再安装。");
            }

            stage = InstallStage.Applying;
            int totalOperations = plan.Count + pluginPlan.Files.Count + pluginMigrations.Count;
            int completedOperations = 0;
            if (plan.Count > 0)
            {
                completedOperations = ApplyFiles(target, appStaging, backupDirectory, plan, applied, log, progress, cancellationToken, totalOperations, completedOperations);
            }
            if (pluginPlan.Files.Count > 0)
            {
                completedOperations = ApplyPluginFiles(pluginDirectory!, pluginStaging, pluginPlan.Files, applied, log, progress, cancellationToken, totalOperations, completedOperations);
            }
            if (pluginMigrations.Count > 0)
            {
                completedOperations = ApplyPluginConfigMigrations(pluginDirectory!, pluginMigrations, backupDirectory!, applied, log, progress, cancellationToken, totalOperations, completedOperations);
            }

            stage = InstallStage.Verifying;
            Report(progress, InstallStage.Verifying, 93, "正在校验安装结果…");
            if (needAppWork)
            {
                List<InstalledFileComparison> after = PayloadInspector.Inspect(target, manifest);
                InstalledFileComparison? mismatch = after.FirstOrDefault(x => x.State != InstalledFileState.Match);
                if (mismatch is not null)
                {
                    throw new InstallerException(InstallFailureKind.VerificationFailed, $"安装后文件校验不一致：{mismatch.Path}");
                }
            }
            if (pluginPlan.Files.Count > 0)
            {
                VerifyPluginFiles(pluginDirectory!, pluginPlan.Files);
            }
            if (pluginMigrations.Count > 0)
            {
                VerifyPluginConfigMigrations(pluginDirectory!, pluginMigrations);
            }

            Report(progress, InstallStage.Completed, 100, "插件注入功能和内置插件已安装完成。");
            TryLog(log, $"安装成功：Starward 替换 {changed.Count} 个、新增 {added.Count} 个；插件写入 {pluginPlan.Files.Count} 个文件到 {pluginDirectory ?? "(未配置)"}；迁移插件配置 {pluginMigrations.Count} 个；新装插件={string.Join(",", pluginPlan.InstalledFolders)}；保留插件={string.Join(",", pluginPlan.PreservedFolders)}；backup={backupDirectory ?? "(无需备份)"}；耗时 {stopwatch.Elapsed.TotalSeconds:F2}s");
            PruneBackups(workRoot, backupDirectory, log);
            return new InstallResult
            {
                Outcome = InstallOutcome.Installed,
                TargetDirectory = target,
                PreviousVersion = previousVersion,
                InstalledVersion = manifest.ProductVersion,
                ChangedFiles = changed.Count,
                AddedFiles = added.Count,
                BackupDirectory = backupDirectory,
                LogPath = logPath,
                PluginDirectory = pluginDirectory,
                AddedPluginFiles = pluginPlan.Files.Count,
                InstalledPlugins = pluginPlan.InstalledFolders,
                PreservedPlugins = pluginPlan.PreservedFolders,
                Elapsed = stopwatch.Elapsed,
            };
        }
        catch (Exception ex)
        {
            bool rolledBack = true;
            Exception? rollbackError = null;
            if (applied.Count > 0)
            {
                (rolledBack, rollbackError) = Rollback(applied, log);
            }

            InstallFailureKind kind = ex is InstallerException installerException
                ? installerException.Kind
                : Classify(ex, stage);
            string message = ex is InstallerException
                ? ex.Message
                : BuildFailureMessage(kind, ex);
            TryLog(log, $"安装失败：kind={kind}; rolledBack={rolledBack}; error={ex}");
            if (!rolledBack)
            {
                message = $"{message} 自动恢复也未能完成：{rollbackError?.Message ?? "未知错误"}";
                kind = InstallFailureKind.RollbackFailed;
            }
            throw new InstallerException(kind, message, ex)
            {
                RolledBack = rolledBack,
                LogPath = logPath,
                BackupDirectory = backupDirectory,
            };
        }
        finally
        {
            try
            {
                if (Directory.Exists(stagingRoot))
                {
                    Directory.Delete(stagingRoot, recursive: true);
                }
            }
            catch (Exception ex)
            {
                TryLog(log, $"清理临时目录失败：{ex.Message}");
            }
            try
            {
                log?.Dispose();
            }
            catch (Exception)
            {
            }
        }
    }

    public static string DisplayVersion(string? version)
    {
        return string.IsNullOrWhiteSpace(version) ? "未知版本" : version.Trim();
    }

    private void ExtractPayload(
        PayloadPackage package,
        string stagingDirectory,
        StreamWriter? log,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken,
        int percentStart,
        int percentSpan,
        string actionText,
        string logLabel)
    {
        PayloadManifest manifest = package.Manifest;
        int total = manifest.Files.Count;
        using var archive = new ZipArchive(package.OpenArchive(), ZipArchiveMode.Read, leaveOpen: false);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                continue;
            }
            string normalized = PayloadPath.NormalizeRelative(entry.FullName);
            if (!entries.TryAdd(normalized, entry))
            {
                throw new InstallerException(InstallFailureKind.PayloadInvalid, $"安装包内包含重复文件：{normalized}");
            }
        }
        if (entries.Count != total)
        {
            throw new InstallerException(InstallFailureKind.PayloadInvalid, "安装包文件数量与清单不一致，请重新获取完整的安装器。");
        }
        foreach (PayloadFileEntry file in manifest.Files)
        {
            if (!entries.ContainsKey(file.Path))
            {
                throw new InstallerException(InstallFailureKind.PayloadInvalid, $"安装包缺少文件：{file.Path}");
            }
        }

        int done = 0;
        foreach (PayloadFileEntry file in manifest.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ZipArchiveEntry entry = entries[file.Path];
            if (entry.Length != file.Length)
            {
                throw new InstallerException(InstallFailureKind.PayloadInvalid, $"安装包文件大小不一致：{file.Path}");
            }
            string destination = PayloadPath.ToFullPath(stagingDirectory, file.Path);
            string? parent = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }
            using (Stream input = entry.Open())
            using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.SequentialScan))
            {
                input.CopyTo(output, BufferSize);
            }
            string hash = PayloadInspector.ComputeSha256(destination);
            if (!string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InstallerException(InstallFailureKind.PayloadInvalid, $"安装包文件校验失败：{file.Path}");
            }
            done++;
            Report(progress, InstallStage.Extracting, percentStart + (int)(done * (double)percentSpan / total), $"{actionText}（{done}/{total}）…");
        }
        TryLog(log, $"{logLabel}已解压并校验：{done} 个文件。");
    }

    private void BackupFiles(
        string target,
        List<InstalledFileComparison> changed,
        string backupDirectory,
        string previousVersion,
        StreamWriter? log,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(backupDirectory);
        int done = 0;
        foreach (InstalledFileComparison file in changed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.ExistingSha256 is null)
            {
                throw new InstallerException(InstallFailureKind.BackupFailed, $"无法读取原文件，不能安全备份：{file.Path}");
            }
            string source = PayloadPath.ToFullPath(target, file.Path);
            string destination = PayloadPath.ToFullPath(backupDirectory, file.Path);
            string? parent = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }
            File.Copy(source, destination, overwrite: false);
            string backupHash = PayloadInspector.ComputeSha256(destination);
            if (!string.Equals(backupHash, file.ExistingSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InstallerException(InstallFailureKind.BackupFailed, $"备份文件校验失败：{file.Path}");
            }
            done++;
            Report(progress, InstallStage.BackingUp, 36 + (int)(done * 14.0 / changed.Count), $"正在备份原有文件（{done}/{changed.Count}）…");
        }
        try
        {
            var metadata = new
            {
                createdAt = DateTimeOffset.Now.ToString("O"),
                targetDirectory = target,
                previousVersion,
                files = changed.Select(x => new { path = x.Path, length = x.ExistingLength, sha256 = x.ExistingSha256 }),
            };
            File.WriteAllText(Path.Combine(backupDirectory, "installer-backup.json"), JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InstallerException(InstallFailureKind.BackupFailed, "写入备份记录失败。", ex);
        }
        TryLog(log, $"已备份 {done} 个原有文件到 {backupDirectory}");
    }

    private int ApplyFiles(
        string target,
        string stagingDirectory,
        string? backupDirectory,
        List<(string Path, bool Existed, string? BackupSha256, string ExpectedSha256)> plan,
        List<AppliedFile> applied,
        StreamWriter? log,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken,
        int totalOperations,
        int completedOperations)
    {
        int done = 0;
        string token = Guid.NewGuid().ToString("N")[..8];
        foreach ((string relativePath, bool existed, string? backupSha256, string expectedSha256) in plan)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string source = PayloadPath.ToFullPath(stagingDirectory, relativePath);
            string destination = PayloadPath.ToFullPath(target, relativePath);
            string? parent = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(parent))
            {
                InstallerPathSafety.EnsureNoReparsePoints(parent);
                Directory.CreateDirectory(parent);
                InstallerPathSafety.EnsureNoReparsePoints(parent);
            }
            string temporary = $"{destination}.starward-installer-{token}.tmp";
            try
            {
                File.Copy(source, temporary, overwrite: false);
                string copiedHash = PayloadInspector.ComputeSha256(temporary);
                if (!string.Equals(copiedHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InstallerException(InstallFailureKind.PayloadInvalid, $"写入前的文件校验失败：{relativePath}");
                }
                File.Move(temporary, destination, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(temporary))
                    {
                        File.Delete(temporary);
                    }
                }
                catch (Exception)
                {
                }
                throw;
            }
            string? backupPath = existed ? PayloadPath.ToFullPath(backupDirectory!, relativePath) : null;
            applied.Add(new AppliedFile(destination, backupPath, existed, relativePath, null, backupSha256));
            done++;
            completedOperations++;
            Report(progress, InstallStage.Applying, 51 + (int)(completedOperations * 41.0 / totalOperations), $"正在安装插件注入功能（{done}/{plan.Count}）…");
        }
        TryLog(log, $"已写入 {done} 个 Starward 文件。");
        return completedOperations;
    }

    private int ApplyPluginFiles(
        string pluginDirectory,
        string stagingDirectory,
        List<PayloadFileEntry> files,
        List<AppliedFile> applied,
        StreamWriter? log,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken,
        int totalOperations,
        int completedOperations)
    {
        int done = 0;
        string token = Guid.NewGuid().ToString("N")[..8];
        try
        {
            Directory.CreateDirectory(pluginDirectory);
            foreach (PayloadFileEntry entry in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string source = PayloadPath.ToFullPath(stagingDirectory, entry.Path);
                string destination = PayloadPath.ToFullPath(pluginDirectory, entry.Path);
                string? parent = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(parent))
                {
                    InstallerPathSafety.EnsureNoReparsePoints(parent);
                    Directory.CreateDirectory(parent);
                    InstallerPathSafety.EnsureNoReparsePoints(parent);
                }
                string temporary = $"{destination}.starward-installer-{token}.tmp";
                try
                {
                    File.Copy(source, temporary, overwrite: false);
                    string copiedHash = PayloadInspector.ComputeSha256(temporary);
                    if (!string.Equals(copiedHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InstallerException(InstallFailureKind.PluginInstallFailed, $"写入前插件文件校验失败：{entry.Path}");
                    }
                    File.Move(temporary, destination, overwrite: true);
                }
                catch
                {
                    try
                    {
                        if (File.Exists(temporary))
                        {
                            File.Delete(temporary);
                        }
                    }
                    catch (Exception)
                    {
                    }
                    throw;
                }
                applied.Add(new AppliedFile(destination, null, false, $"插件 {entry.Path}", pluginDirectory, null));
                done++;
                completedOperations++;
                Report(progress, InstallStage.Applying, 51 + (int)(completedOperations * 41.0 / totalOperations), $"正在安装内置插件（{done}/{files.Count}）…");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            throw new InstallerException(InstallFailureKind.PluginInstallFailed, $"安装内置插件失败：{ex.Message}", ex);
        }
        TryLog(log, $"已安装内置插件文件 {done} 个到 {pluginDirectory}");
        return completedOperations;
    }

    private static void VerifyPluginFiles(string pluginDirectory, List<PayloadFileEntry> files)
    {
        foreach (PayloadFileEntry entry in files)
        {
            string fullPath = PayloadPath.ToFullPath(pluginDirectory, entry.Path);
            if (!File.Exists(fullPath))
            {
                throw new InstallerException(InstallFailureKind.VerificationFailed, $"内置插件文件缺失：{entry.Path}");
            }
            if (new FileInfo(fullPath).Length != entry.Length || !string.Equals(PayloadInspector.ComputeSha256(fullPath), entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InstallerException(InstallFailureKind.VerificationFailed, $"内置插件文件校验不一致：{entry.Path}");
            }
        }
    }

    private static (bool Success, Exception? Error) Rollback(List<AppliedFile> applied, StreamWriter? log)
    {
        Exception? firstError = null;
        string token = Guid.NewGuid().ToString("N")[..8];
        for (int i = applied.Count - 1; i >= 0; i--)
        {
            AppliedFile item = applied[i];
            try
            {
                string destination = item.DestinationPath;
                if (item.Existed)
                {
                    if (item.BackupPath is null)
                    {
                        throw new IOException("缺少备份文件，无法恢复原有文件。");
                    }
                    string temporary = $"{destination}.starward-rollback-{token}.tmp";
                    try
                    {
                        File.Copy(item.BackupPath, temporary, overwrite: true);
                        if (item.BackupSha256 is null
                            || !string.Equals(PayloadInspector.ComputeSha256(temporary), item.BackupSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new IOException($"备份文件校验失败，拒绝回滚：{item.Label}");
                        }
                        File.Move(temporary, destination, overwrite: true);
                    }
                    finally
                    {
                        try
                        {
                            if (File.Exists(temporary))
                            {
                                File.Delete(temporary);
                            }
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
                else
                {
                    if (File.Exists(destination))
                    {
                        File.Delete(destination);
                    }
                    if (item.CleanupRoot is not null)
                    {
                        TryRemoveEmptyDirectories(Path.GetDirectoryName(destination), item.CleanupRoot);
                    }
                }
                TryLog(log, $"已恢复：{item.Label}");
            }
            catch (Exception ex)
            {
                TryLog(log, $"恢复失败：{item.Label}; error={ex}");
                firstError ??= ex;
            }
        }
        return (firstError is null, firstError);
    }

    private static void TryRemoveEmptyDirectories(string? directory, string stopAtRoot)
    {
        try
        {
            string root = Path.GetFullPath(stopAtRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string? current = directory is null ? null : Path.GetFullPath(directory);
            while (current is not null && current.Length > root.Length && current.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(current) || Directory.EnumerateFileSystemEntries(current).Any())
                {
                    break;
                }
                Directory.Delete(current);
                current = Path.GetDirectoryName(current);
            }
        }
        catch (Exception)
        {
        }
    }

    private static PluginPlan PlanPlugins(string? pluginDirectory, PayloadManifest? manifest)
    {
        if (pluginDirectory is null || manifest is null)
        {
            return new PluginPlan([], [], []);
        }
        if (File.Exists(pluginDirectory))
        {
            throw new InstallerException(InstallFailureKind.PluginInstallFailed, $"插件安装位置被一个文件占用，无法创建插件目录：{pluginDirectory}");
        }
        var groups = new List<PluginGroup>();
        var byFolder = new Dictionary<string, PluginGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (PayloadFileEntry entry in manifest.Files)
        {
            int slash = entry.Path.IndexOf('/');
            if (slash <= 0 || slash == entry.Path.Length - 1)
            {
                throw new InstallerException(InstallFailureKind.PayloadInvalid, $"内置插件包路径无效：{entry.Path}");
            }
            string folder = entry.Path[..slash];
            if (!byFolder.TryGetValue(folder, out PluginGroup? group))
            {
                group = new PluginGroup(folder, []);
                byFolder.Add(folder, group);
                groups.Add(group);
            }
            group.Files.Add(entry);
        }
        var files = new List<PayloadFileEntry>();
        var installed = new List<string>();
        var preserved = new List<string>();
        foreach (PluginGroup group in groups)
        {
            string folderPath = PayloadPath.ToFullPath(pluginDirectory, group.FolderName);
            bool hasExistingContent = false;
            try
            {
                if (Directory.Exists(folderPath) && (File.GetAttributes(folderPath) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InstallerException(InstallFailureKind.PluginInstallFailed, $"插件目录包含重解析点：{folderPath}");
                }
                hasExistingContent = Directory.Exists(folderPath) && Directory.EnumerateFileSystemEntries(folderPath).Any();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                throw new InstallerException(InstallFailureKind.PluginInstallFailed, $"无法读取已有插件目录：{folderPath}。{ex.Message}", ex);
            }
            if (hasExistingContent)
            {
                preserved.Add(group.FolderName);
            }
            else
            {
                installed.Add(group.FolderName);
                files.AddRange(group.Files);
            }
        }
        return new PluginPlan(files, installed, preserved);
    }

    private static readonly HashSet<string> SupportRuleKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "GameVersion", "SupportedGameVersions", "GameVersions", "游戏版本", "支持游戏版本",
    };

    private static List<PluginConfigMigration> PlanPluginConfigMigrations(string? pluginDirectory, PayloadPackage? pluginPayload, PluginPlan plan)
    {
        var migrations = new List<PluginConfigMigration>();
        if (pluginDirectory is null || pluginPayload is null || plan.PreservedFolders.Count == 0)
        {
            return migrations;
        }
        try
        {
            using ZipArchive archive = new(pluginPayload.OpenArchive(), ZipArchiveMode.Read, leaveOpen: false);
            foreach (string folder in plan.PreservedFolders)
            {
                BundledPluginMetadata? bundled = ReadBundledPluginMetadata(archive, folder);
                if (bundled is null)
                {
                    continue;
                }
                string relativePath = $"{folder}/config.ini";
                string configPath = PayloadPath.ToFullPath(pluginDirectory, relativePath);
                if (!File.Exists(configPath) || (File.GetAttributes(configPath) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }
                string? existingRule = PluginGameVersionGuard.ReadSupportRule(configPath);
                string? ruleToInsert = string.IsNullOrWhiteSpace(existingRule) ? bundled.SupportRule : null;
                if (!TryBuildMigratedPluginConfig(configPath, ruleToInsert, bundled.GeneralName, bundled.SectionNames, out byte[] content, out string sha256))
                {
                    continue;
                }
                string effectiveRule = existingRule ?? bundled.SupportRule ?? string.Empty;
                migrations.Add(new PluginConfigMigration(folder, relativePath, content, sha256, effectiveRule));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException)
        {
            throw new InstallerException(InstallFailureKind.PluginInstallFailed, $"读取内置插件配置元数据失败：{ex.Message}", ex);
        }
        return migrations;
    }

    private static BundledPluginMetadata? ReadBundledPluginMetadata(ZipArchive archive, string folder)
    {
        string expected = $"{folder}/config.ini";
        ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(x => string.Equals(x.FullName.Replace('\\', '/'), expected, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            return null;
        }
        using StreamReader reader = new(entry.Open(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string? supportRule = null;
        string? generalName = null;
        var sectionNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string section = string.Empty;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] is ';' or '#')
            {
                continue;
            }
            if (trimmed[0] == '[' && trimmed[^1] == ']')
            {
                section = trimmed[1..^1].Trim();
                continue;
            }
            if (section.Length == 0)
            {
                continue;
            }
            int equal = line.IndexOf('=');
            if (equal <= 0)
            {
                continue;
            }
            string key = line[..equal].Trim();
            string value = line[(equal + 1)..].Trim();
            if (value.Length == 0)
            {
                continue;
            }
            if (key.Equals("Name", StringComparison.OrdinalIgnoreCase))
            {
                if (section.Equals("General", StringComparison.OrdinalIgnoreCase))
                {
                    generalName = value;
                }
                else
                {
                    sectionNames[section] = value;
                }
            }
            else if (section.Equals("General", StringComparison.OrdinalIgnoreCase) && supportRule is null && SupportRuleKeys.Contains(key))
            {
                supportRule = value;
            }
        }
        return new BundledPluginMetadata(supportRule, generalName, sectionNames);
    }

    private static bool TryBuildMigratedPluginConfig(
        string configPath,
        string? rule,
        string? generalName,
        IReadOnlyDictionary<string, string> bundledSectionNames,
        out byte[] content,
        out string sha256)
    {
        content = [];
        sha256 = string.Empty;
        try
        {
            byte[] original = File.ReadAllBytes(configPath);
            bool hasBom = original.AsSpan().StartsWith(Encoding.UTF8.Preamble);
            string text = new UTF8Encoding(false, true).GetString(original, hasBom ? 3 : 0, original.Length - (hasBom ? 3 : 0));
            if (text.Length > 0 && text[0] == '\uFEFF')
            {
                text = text[1..];
            }
            string newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            List<string> lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();
            var sectionHeaders = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var sectionsWithName = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool hasRule = false;
            string section = string.Empty;
            for (int i = 0; i < lines.Count; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.Length == 0 || trimmed[0] is ';' or '#')
                {
                    continue;
                }
                if (trimmed[0] == '[' && trimmed[^1] == ']')
                {
                    section = trimmed[1..^1].Trim();
                    sectionHeaders.TryAdd(section, i);
                    continue;
                }
                if (section.Length == 0)
                {
                    continue;
                }
                int equal = lines[i].IndexOf('=');
                if (equal <= 0)
                {
                    continue;
                }
                string key = lines[i][..equal].Trim();
                string value = lines[i][(equal + 1)..].Trim();
                if (key.Equals("Name", StringComparison.OrdinalIgnoreCase))
                {
                    sectionsWithName.Add(section);
                }
                else if (section.Equals("General", StringComparison.OrdinalIgnoreCase) && value.Length > 0 && SupportRuleKeys.Contains(key))
                {
                    hasRule = true;
                }
            }

            if (!sectionHeaders.TryGetValue("General", out int generalIndex))
            {
                return false;
            }
            var insertions = new Dictionary<int, List<string>>();
            void AddInsertion(int index, string line)
            {
                if (!insertions.TryGetValue(index, out List<string>? additions))
                {
                    additions = [];
                    insertions[index] = additions;
                }
                additions.Add(line);
            }

            if (!string.IsNullOrWhiteSpace(generalName) && !sectionsWithName.Contains("General"))
            {
                AddInsertion(generalIndex, $"Name = {generalName}");
            }
            if (!string.IsNullOrWhiteSpace(rule) && !hasRule)
            {
                AddInsertion(generalIndex, $"GameVersion = {rule}");
            }
            foreach ((string sectionName, string displayName) in bundledSectionNames)
            {
                if (!string.IsNullOrWhiteSpace(displayName)
                    && sectionHeaders.TryGetValue(sectionName, out int headerIndex)
                    && !sectionsWithName.Contains(sectionName))
                {
                    AddInsertion(headerIndex, $"Name = {displayName}");
                }
            }
            if (insertions.Count == 0)
            {
                return false;
            }
            var output = new List<string>(lines.Count + insertions.Values.Sum(x => x.Count));
            for (int i = 0; i < lines.Count; i++)
            {
                output.Add(lines[i]);
                if (insertions.TryGetValue(i, out List<string>? additions))
                {
                    output.AddRange(additions);
                }
            }
            string migrated = string.Join(newline, output);
            content = new UTF8Encoding(hasBom).GetBytes(migrated);
            sha256 = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return false;
        }
    }

    private int ApplyPluginConfigMigrations(
        string pluginDirectory,
        List<PluginConfigMigration> migrations,
        string backupDirectory,
        List<AppliedFile> applied,
        StreamWriter? log,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken,
        int totalOperations,
        int completedOperations)
    {
        int done = 0;
        string token = Guid.NewGuid().ToString("N")[..8];
        try
        {
            foreach (PluginConfigMigration migration in migrations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string destination = PayloadPath.ToFullPath(pluginDirectory, migration.RelativePath);
                string? parent = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(parent))
                {
                    InstallerPathSafety.EnsureNoReparsePoints(parent);
                }
                string originalHash = PayloadInspector.ComputeSha256(destination);
                string backupPath = Path.Combine(backupDirectory, "plugin-configs", migration.FolderName, "config.ini");
                string? backupParent = Path.GetDirectoryName(backupPath);
                if (!string.IsNullOrEmpty(backupParent))
                {
                    Directory.CreateDirectory(backupParent);
                }
                File.Copy(destination, backupPath, overwrite: false);
                if (!string.Equals(PayloadInspector.ComputeSha256(backupPath), originalHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException($"备份插件配置校验失败：{migration.RelativePath}");
                }
                string temporary = $"{destination}.starward-installer-{token}.tmp";
                try
                {
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        stream.Write(migration.Content);
                        stream.Flush(true);
                    }
                    if (!string.Equals(PayloadInspector.ComputeSha256(temporary), migration.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InstallerException(InstallFailureKind.PluginInstallFailed, $"迁移后的插件配置校验失败：{migration.RelativePath}");
                    }
                    File.Move(temporary, destination, overwrite: true);
                }
                finally
                {
                    try
                    {
                        if (File.Exists(temporary))
                        {
                            File.Delete(temporary);
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
                applied.Add(new AppliedFile(destination, backupPath, true, $"插件配置 {migration.RelativePath}", null, originalHash));
                done++;
                completedOperations++;
                Report(progress, InstallStage.Applying, 51 + (int)(completedOperations * 41.0 / totalOperations), $"正在迁移旧插件配置（{done}/{migrations.Count}）…");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            throw new InstallerException(InstallFailureKind.PluginInstallFailed, $"迁移旧插件配置失败：{ex.Message}", ex);
        }
        TryLog(log, $"已迁移旧插件配置 {done} 个：{string.Join(",", migrations.Select(x => x.RelativePath))}");
        return completedOperations;
    }

    private static void VerifyPluginConfigMigrations(string pluginDirectory, List<PluginConfigMigration> migrations)
    {
        foreach (PluginConfigMigration migration in migrations)
        {
            string fullPath = PayloadPath.ToFullPath(pluginDirectory, migration.RelativePath);
            if (!File.Exists(fullPath) || !string.Equals(PayloadInspector.ComputeSha256(fullPath), migration.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InstallerException(InstallFailureKind.VerificationFailed, $"旧插件配置迁移校验失败：{migration.RelativePath}");
            }
            if (!string.Equals(PluginGameVersionGuard.ReadSupportRule(fullPath) ?? string.Empty, migration.Rule, StringComparison.OrdinalIgnoreCase))
            {
                throw new InstallerException(InstallFailureKind.VerificationFailed, $"旧插件配置迁移后无法读取版本规则：{migration.RelativePath}");
            }
        }
    }

    private static void PruneBackups(string workRoot, string? currentBackup, StreamWriter? log)
    {
        try
        {
            string backupsRoot = Path.Combine(workRoot, "backups");
            if (!Directory.Exists(backupsRoot))
            {
                return;
            }
            int kept = 0;
            foreach (string directory in Directory.GetDirectories(backupsRoot).OrderByDescending(Path.GetFileName, StringComparer.Ordinal))
            {
                bool isCurrent = currentBackup is not null && string.Equals(Path.GetFullPath(directory), Path.GetFullPath(currentBackup), StringComparison.OrdinalIgnoreCase);
                if (isCurrent || kept < BackupsToKeep)
                {
                    kept++;
                    continue;
                }
                try
                {
                    Directory.Delete(directory, recursive: true);
                    TryLog(log, $"已清理旧备份：{directory}");
                }
                catch (Exception ex)
                {
                    TryLog(log, $"清理旧备份失败：{directory}; {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            TryLog(log, $"清理旧备份失败：{ex.Message}");
        }
    }

    private static InstallFailureKind Classify(Exception ex, InstallStage stage)
    {
        if (ex is UnauthorizedAccessException or SecurityException)
        {
            return InstallFailureKind.AccessDenied;
        }
        if (stage == InstallStage.Extracting && ex is InvalidDataException)
        {
            return InstallFailureKind.PayloadInvalid;
        }
        return stage switch
        {
            InstallStage.Extracting => InstallFailureKind.ExtractionFailed,
            InstallStage.BackingUp => InstallFailureKind.BackupFailed,
            InstallStage.Applying => InstallFailureKind.CopyFailed,
            InstallStage.Verifying => InstallFailureKind.VerificationFailed,
            _ => InstallFailureKind.Unknown,
        };
    }

    private static string BuildFailureMessage(InstallFailureKind kind, Exception ex)
    {
        return kind switch
        {
            InstallFailureKind.AccessDenied => "没有权限访问安装所需的文件或文件夹。请确认已同意管理员权限，并检查安全软件是否拦截。",
            InstallFailureKind.PayloadInvalid => $"安装包损坏或不完整：{ex.Message}",
            InstallFailureKind.ExtractionFailed => $"释放安装文件失败：{ex.Message}",
            InstallFailureKind.BackupFailed => $"备份原有文件失败：{ex.Message}",
            InstallFailureKind.CopyFailed => $"替换程序文件失败：{ex.Message}",
            InstallFailureKind.VerificationFailed => $"安装后文件校验不一致：{ex.Message}",
            InstallFailureKind.PluginInstallFailed => $"安装内置插件失败：{ex.Message}",
            _ => $"发生意外错误：{ex.Message}",
        };
    }

    private static string NormalizeTarget(string targetDirectory)
    {
        string full = Path.GetFullPath(targetDirectory.Trim().Trim('"'));
        string root = Path.GetPathRoot(full) ?? "";
        return full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }

    private static void EnsureSafeTarget(string path)
    {
        try
        {
            InstallerPathSafety.EnsureNoReparsePoints(path);
        }
        catch (IOException ex)
        {
            throw new InstallerException(InstallFailureKind.AccessDenied, ex.Message, ex);
        }
    }

    private static void Report(IProgress<InstallProgress>? progress, InstallStage stage, int percent, string message)
    {
        progress?.Report(new InstallProgress(stage, Math.Clamp(percent, 0, 100), message));
    }

    private static void TryLog(StreamWriter? log, string message)
    {
        if (log is null)
        {
            return;
        }
        try
        {
            log.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
        }
        catch (Exception)
        {
        }
    }

    private sealed record AppliedFile(string DestinationPath, string? BackupPath, bool Existed, string Label, string? CleanupRoot, string? BackupSha256);

    private sealed record PluginGroup(string FolderName, List<PayloadFileEntry> Files);

    private sealed record PluginPlan(List<PayloadFileEntry> Files, List<string> InstalledFolders, List<string> PreservedFolders);

    private sealed record PluginConfigMigration(string FolderName, string RelativePath, byte[] Content, string Sha256, string Rule);

    private sealed record BundledPluginMetadata(string? SupportRule, string? GeneralName, Dictionary<string, string> SectionNames);
}
