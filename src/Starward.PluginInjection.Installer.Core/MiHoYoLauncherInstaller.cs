using System.Diagnostics;
using System.IO.Compression;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Starward.PluginInjection.Installer;

public enum MiHoYoInstallStatus
{
    Found,
    NotFound,
    Incomplete,
}

public sealed record MiHoYoInstallation(MiHoYoInstallStatus Status, string? InstallDirectory, string? Version, string? VersionDirectory, string? FeappPath, string? Detail);

public static class MiHoYoLauncherLocator
{
    private const string ProductName = "米哈游启动器";

    public static MiHoYoInstallation Locate()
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
        var fallback = new List<string>();
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            fallback.Add(Path.Combine(programFiles, "miHoYo Launcher"));
        }
        return ResolveInstallation(recorded, registryRecordFound, fallback);
    }

    public static MiHoYoInstallation ResolveInstallation(IEnumerable<string> recordedDirectories, bool registryRecordFound, IEnumerable<string> fallbackDirectories)
    {
        var candidates = new List<string>();
        foreach (string? raw in recordedDirectories.Concat(fallbackDirectories))
        {
            string? directory = NormalizeDirectory(raw);
            if (directory is not null && !candidates.Contains(directory, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(directory);
            }
        }
        foreach (string directory in candidates)
        {
            if (TryResolveVersion(directory, out string? version, out string? versionDir, out string? feapp))
            {
                return new MiHoYoInstallation(MiHoYoInstallStatus.Found, directory, version, versionDir, feapp, null);
            }
        }
        string? existing = candidates.FirstOrDefault(x => File.Exists(Path.Combine(x, "launcher.exe")) || Directory.Exists(x));
        if (existing is not null)
        {
            return new MiHoYoInstallation(MiHoYoInstallStatus.Incomplete, existing, null, null, null, "检测到米哈游启动器目录，但没有找到可用的版本资源。");
        }
        if (registryRecordFound)
        {
            return new MiHoYoInstallation(MiHoYoInstallStatus.Incomplete, recordedDirectories.FirstOrDefault(), null, null, null, "检测到米哈游启动器的安装记录，但找不到 launcher.exe。");
        }
        return new MiHoYoInstallation(MiHoYoInstallStatus.NotFound, null, null, null, null, null);
    }

    private static bool TryResolveVersion(string directory, out string? version, out string? versionDir, out string? feapp)
    {
        version = null;
        versionDir = null;
        feapp = null;
        try
        {
            if (!File.Exists(Path.Combine(directory, "launcher.exe")))
            {
                return false;
            }
            var versions = new List<(Version Parsed, string Name, string Directory, string Feapp)>();
            foreach (string sub in Directory.EnumerateDirectories(directory))
            {
                string feappPath = Path.Combine(sub, "resources", "feapp.dat");
                string hyp = Path.Combine(sub, "HYP.exe");
                if (!File.Exists(feappPath) || !File.Exists(hyp))
                {
                    continue;
                }
                string name = Path.GetFileName(sub);
                if (Version.TryParse(name, out Version? parsed))
                {
                    versions.Add((parsed, name, sub, feappPath));
                }
            }
            if (versions.Count == 0)
            {
                return false;
            }
            var selected = versions.OrderByDescending(x => x.Parsed).First();
            version = selected.Name;
            versionDir = selected.Directory;
            feapp = selected.Feapp;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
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
                    string name = displayName?.Trim() ?? "";
                    if (!name.Contains("米哈游启动器", StringComparison.OrdinalIgnoreCase) && !name.Equals("miHoYo Launcher", StringComparison.OrdinalIgnoreCase) && !name.Equals("HoYoPlay", StringComparison.OrdinalIgnoreCase))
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
}

public static class MiHoYoProcess
{
    public static bool IsRunning(string installDirectory)
    {
        foreach (string name in new[] { "HYP", "launcher" })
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
            try
            {
                foreach (Process process in processes)
                {
                    try
                    {
                        if (process.HasExited)
                        {
                            continue;
                        }
                        string? path = process.MainModule?.FileName;
                        if (name.Equals("HYP", StringComparison.OrdinalIgnoreCase) || (!string.IsNullOrEmpty(path) && path.StartsWith(installDirectory, StringComparison.OrdinalIgnoreCase)))
                        {
                            return true;
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            finally
            {
                foreach (Process process in processes)
                {
                    process.Dispose();
                }
            }
        }
        return false;
    }
}

public static class MiHoYoPayload
{
    public const string PatchResourceName = "Starward.PluginInjection.Installer.mihoyo.patch.bin";

    public static byte[] LoadEmbedded(System.Reflection.Assembly assembly)
    {
        using Stream stream = assembly.GetManifestResourceStream(PatchResourceName)
            ?? throw new InvalidDataException("安装器缺少米哈游启动器精简补丁，请重新获取完整安装器。");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}

public sealed class MiHoYoInstallOptions
{
    public required string InstallDirectory { get; init; }

    public required byte[] PatchData { get; init; }

    public string? WorkRoot { get; init; }

    public Func<bool>? IsLauncherRunning { get; init; }
}

public enum MiHoYoPatchOutcome
{
    Installed,
    AlreadyPatched,
    LegacyPatched,
}

public sealed class MiHoYoPatchResult
{
    public required MiHoYoPatchOutcome Outcome { get; init; }

    public required string InstallDirectory { get; init; }

    public required string Version { get; init; }

    public required string TargetFilePath { get; init; }

    public string? BackupFilePath { get; init; }

    public string? LogPath { get; init; }

    public TimeSpan Elapsed { get; init; }
}

public sealed class MiHoYoLauncherInstaller
{
    private const int BufferSize = 1024 * 1024;

    private const string RequiredVersion = "1.20.1.392";

    private const string TargetRelativePath = RequiredVersion + "/resources/feapp.dat";

    public static string RequiredLauncherVersion => RequiredVersion;

    public static bool IsInstallationSupported(MiHoYoInstallation? installation)
    {
        if (installation is not { Status: MiHoYoInstallStatus.Found, InstallDirectory: not null, VersionDirectory: not null }
            || !string.Equals(installation.Version, RequiredVersion, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        try
        {
            return string.Equals(Path.GetFullPath(installation.VersionDirectory), Path.GetFullPath(Path.Combine(installation.InstallDirectory, RequiredVersion)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private readonly MiHoYoInstallOptions _options;

    public MiHoYoLauncherInstaller(MiHoYoInstallOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.InstallDirectory))
        {
            throw new ArgumentException("缺少米哈游启动器安装目录。", nameof(options));
        }
        ArgumentNullException.ThrowIfNull(options.PatchData);
        _options = options;
    }

    public MiHoYoPatchResult Run(IProgress<InstallProgress>? progress = null)
    {
        var stopwatch = Stopwatch.StartNew();
        string installDir = Path.GetFullPath(_options.InstallDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        try
        {
            InstallerPathSafety.EnsureNoReparsePoints(installDir);
        }
        catch (IOException ex)
        {
            throw new InstallerException(InstallFailureKind.MiHoYoPatchFailed, ex.Message, ex);
        }
        Report(progress, 0, "正在检查米哈游启动器…");
        PatchPlan patch = ParsePatch(_options.PatchData);
        string target = PayloadPath.ToFullPath(installDir, TargetRelativePath);
        string versionDir = Path.Combine(installDir, RequiredVersion);
        if (!File.Exists(target) || !File.Exists(Path.Combine(versionDir, "HYP.exe")))
        {
            string detected = "未知版本";
            try
            {
                MiHoYoInstallation? found = MiHoYoLauncherLocator.ResolveInstallation([installDir], true, []);
                detected = found.Version ?? detected;
            }
            catch (Exception)
            {
            }
            throw new InstallerException(InstallFailureKind.MiHoYoUnsupportedVersion, $"本安装器内置的米哈游启动器补丁仅适配 {RequiredVersion}，当前检测到 {detected}，无法安全套用。");
        }

        byte[] installed = File.ReadAllBytes(target);
        string installedHash = Sha256(installed);
        if (installed.Length == patch.TargetLength && string.Equals(installedHash, patch.TargetSha256, StringComparison.OrdinalIgnoreCase))
        {
            Report(progress, 100, "米哈游启动器插件注入功能已经就绪。");
            return new MiHoYoPatchResult { Outcome = MiHoYoPatchOutcome.AlreadyPatched, InstallDirectory = installDir, Version = RequiredVersion, TargetFilePath = target, Elapsed = stopwatch.Elapsed };
        }
        if (installed.Length != patch.OriginalLength || !string.Equals(installedHash, patch.OriginalSha256, StringComparison.OrdinalIgnoreCase))
        {
            if (HasAbyssInjectionEntries(installed))
            {
                Report(progress, 100, "检测到已安装的旧版深渊插件注入界面，保留现有增强组件。");
                return new MiHoYoPatchResult { Outcome = MiHoYoPatchOutcome.LegacyPatched, InstallDirectory = installDir, Version = RequiredVersion, TargetFilePath = target, Elapsed = stopwatch.Elapsed };
            }
            throw new InstallerException(InstallFailureKind.MiHoYoPatchFailed, $"当前米哈游启动器界面资源既不是受支持的原始 {RequiredVersion} 版本，也不是可识别的深渊旧版增强界面，无法应用精简补丁。请使用官方启动器的修复功能恢复原始界面资源后再试。");
        }
        Func<bool> running = _options.IsLauncherRunning ?? (() => MiHoYoProcess.IsRunning(installDir));
        if (running())
        {
            throw new InstallerException(InstallFailureKind.MiHoYoRunning, "米哈游启动器正在运行，请先完全退出后再安装。");
        }

        Report(progress, 12, "正在校验内置精简补丁…");
        byte[] patched = ApplyPatch(installed, patch);
        if (!string.Equals(Sha256(patched), patch.TargetSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InstallerException(InstallFailureKind.PayloadInvalid, "米哈游启动器精简补丁校验失败，安装器可能已损坏。");
        }

        string workRoot = _options.WorkRoot ?? InstallerWorkspace.Root;
        if (_options.WorkRoot is null)
        {
            InstallerWorkspace.EnsureRoot();
        }
        workRoot = Path.GetFullPath(workRoot);
        string logsDir = Path.Combine(workRoot, "logs");
        string stagingRoot = Path.Combine(workRoot, "staging", Guid.NewGuid().ToString("N"));
        string staging = Path.Combine(stagingRoot, "feapp.dat");
        string? backupDir = null;
        string? logPath = null;
        StreamWriter? log = null;
        bool targetModified = false;
        try
        {
            Directory.CreateDirectory(logsDir);
            logPath = Path.Combine(logsDir, $"mihoyo-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}.log");
            log = new StreamWriter(new FileStream(logPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.SequentialScan), new UTF8Encoding(false)) { AutoFlush = true };
            Log(log, $"开始安装米哈游启动器精简补丁：dir={installDir}; version={RequiredVersion}; target={target}; patchBytes={_options.PatchData.Length}");

            Directory.CreateDirectory(stagingRoot);
            File.WriteAllBytes(staging, patched);
            Report(progress, 35, "补丁应用校验通过");

            backupDir = Path.Combine(workRoot, "backups", $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}");
            Directory.CreateDirectory(backupDir);
            string backupFile = Path.Combine(backupDir, "feapp.dat");
            Report(progress, 45, "正在备份米哈游启动器原始界面资源…");
            File.Copy(target, backupFile, overwrite: false);
            if (!string.Equals(Sha256(File.ReadAllBytes(backupFile)), patch.OriginalSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InstallerException(InstallFailureKind.MiHoYoPatchFailed, "备份米哈游启动器原始界面资源校验失败。");
            }
            Log(log, $"原文件已备份：{backupFile}; sha256={installedHash}");

            if (running())
            {
                throw new InstallerException(InstallFailureKind.MiHoYoRunning, "米哈游启动器正在运行，请先完全退出后再安装。");
            }
            Report(progress, 60, "正在写入米哈游启动器插件注入界面…");
            string temporary = target + ".abyss-installer.tmp";
            try
            {
                File.Copy(staging, temporary, overwrite: true);
                byte[] temporaryBytes = File.ReadAllBytes(temporary);
                if (temporaryBytes.Length != patch.TargetLength
                    || !string.Equals(Sha256(temporaryBytes), patch.TargetSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InstallerException(InstallFailureKind.MiHoYoPatchFailed, "写入前米哈游界面资源校验失败，已取消替换。");
                }
                File.Move(temporary, target, overwrite: true);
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
            targetModified = true;

            Report(progress, 85, "正在校验米哈游启动器补丁…");
            byte[] written = File.ReadAllBytes(target);
            if (written.Length != patch.TargetLength || !string.Equals(Sha256(written), patch.TargetSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InstallerException(InstallFailureKind.MiHoYoPatchFailed, "写入后的米哈游启动器界面资源校验失败。");
            }
            Report(progress, 100, "米哈游启动器插件注入功能安装完成。");
            Log(log, $"安装成功：{target}; backup={backupFile}; targetSha256={patch.TargetSha256}; elapsed={stopwatch.Elapsed.TotalSeconds:F2}s");
            return new MiHoYoPatchResult
            {
                Outcome = MiHoYoPatchOutcome.Installed,
                InstallDirectory = installDir,
                Version = RequiredVersion,
                TargetFilePath = target,
                BackupFilePath = backupFile,
                LogPath = logPath,
                Elapsed = stopwatch.Elapsed,
            };
        }
        catch (Exception ex)
        {
            bool rolledBack = true;
            Exception? rollbackError = null;
            if (targetModified && backupDir is not null)
            {
                try
                {
                    string backupFile = Path.Combine(backupDir, "feapp.dat");
                    string temporary = target + ".abyss-rollback.tmp";
                    File.Copy(backupFile, temporary, overwrite: true);
                    byte[] rollbackBytes = File.ReadAllBytes(temporary);
                    if (rollbackBytes.Length != patch.OriginalLength
                        || !string.Equals(Sha256(rollbackBytes), patch.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException("米哈游原始界面资源备份校验失败，拒绝回滚。");
                    }
                    File.Move(temporary, target, overwrite: true);
                    Log(log, "已回滚米哈游启动器原始界面资源。");
                }
                catch (Exception rex)
                {
                    rolledBack = false;
                    rollbackError = rex;
                    Log(log, $"回滚失败：{rex}");
                }
            }
            InstallFailureKind kind = ex is InstallerException ie ? ie.Kind : (ex is UnauthorizedAccessException ? InstallFailureKind.AccessDenied : InstallFailureKind.MiHoYoPatchFailed);
            string message = ex is InstallerException ? ex.Message : $"修改米哈游启动器失败：{ex.Message}";
            if (!rolledBack)
            {
                message += $" 自动回滚失败：{rollbackError?.Message}";
                kind = InstallFailureKind.RollbackFailed;
            }
            Log(log, $"安装失败：kind={kind}; rolledBack={rolledBack}; error={ex}");
            throw new InstallerException(kind, message, ex) { RolledBack = rolledBack, LogPath = logPath, BackupDirectory = backupDir };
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
            catch (Exception)
            {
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

    public static string GetOriginalSha256(byte[] patchData) => ParsePatch(patchData).OriginalSha256;

    public static string GetTargetSha256(byte[] patchData) => ParsePatch(patchData).TargetSha256;

    public static LauncherInjectionState InspectState(MiHoYoInstallation? installation, byte[] patchData)
    {
        if (installation is not { Status: MiHoYoInstallStatus.Found, FeappPath: not null })
        {
            return LauncherInjectionState.Unknown;
        }
        return InspectFile(installation.FeappPath, patchData);
    }

    public static LauncherInjectionState InspectSupportedDirectoryState(string installDir, byte[] patchData)
    {
        try
        {
            string target = PayloadPath.ToFullPath(Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), TargetRelativePath);
            return InspectFile(target, patchData);
        }
        catch (Exception)
        {
            return LauncherInjectionState.Unknown;
        }
    }

    public static LauncherInjectionState InspectState(string installDir, byte[] patchData)
    {
        return InspectSupportedDirectoryState(installDir, patchData);
    }

    private static LauncherInjectionState InspectFile(string target, byte[] patchData)
    {
        try
        {
            PatchPlan patch = ParsePatch(patchData);
            if (!File.Exists(target))
            {
                return LauncherInjectionState.Unknown;
            }
            byte[] installed = File.ReadAllBytes(target);
            string hash = Sha256(installed);
            if (installed.Length == patch.TargetLength && string.Equals(hash, patch.TargetSha256, StringComparison.OrdinalIgnoreCase))
            {
                return LauncherInjectionState.Current;
            }
            if (installed.Length == patch.OriginalLength && string.Equals(hash, patch.OriginalSha256, StringComparison.OrdinalIgnoreCase))
            {
                return LauncherInjectionState.NotInjected;
            }
            return HasAbyssInjectionEntries(installed) ? LauncherInjectionState.Outdated : LauncherInjectionState.Unknown;
        }
        catch (Exception)
        {
            return LauncherInjectionState.Unknown;
        }
    }

    private static bool HasAbyssInjectionEntries(byte[] installed)
    {
        try
        {
            using var stream = new MemoryStream(installed, writable: false);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
            var names = archive.Entries.Select(x => x.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return names.Contains("abyss-injection.js") && names.Contains("abyss-injection.css") && names.Contains("index.html");
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static PatchPlan ParsePatch(byte[] data)
    {
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
            byte[] magic = reader.ReadBytes(6);
            if (!magic.SequenceEqual(new byte[] { 0x41, 0x42, 0x50, 0x46, 0x31, 0x00 }))
            {
                throw new InvalidDataException("补丁标识无效。");
            }
            long originalLength = checked((long)reader.ReadUInt64());
            long targetLength = checked((long)reader.ReadUInt64());
            string originalSha = Convert.ToHexString(reader.ReadBytes(32)).ToLowerInvariant();
            string targetSha = Convert.ToHexString(reader.ReadBytes(32)).ToLowerInvariant();
            uint count = reader.ReadUInt32();
            if (originalLength <= 0 || originalLength > int.MaxValue || targetLength <= 0 || targetLength > int.MaxValue || count == 0 || count > 100000)
            {
                throw new InvalidDataException("补丁头信息无效。");
            }
            var segments = new List<PatchSegment>((int)count);
            long total = 0;
            for (int i = 0; i < count; i++)
            {
                byte type = reader.ReadByte();
                if (type == 0)
                {
                    long offset = checked((long)reader.ReadUInt64());
                    int length = checked((int)reader.ReadUInt32());
                    if (offset < 0 || length <= 0 || offset + length > originalLength)
                    {
                        throw new InvalidDataException("补丁复制片段越界。");
                    }
                    segments.Add(new PatchSegment(type, offset, length, null));
                    total += length;
                }
                else if (type == 1)
                {
                    int length = checked((int)reader.ReadUInt32());
                    byte[] literal = reader.ReadBytes(length);
                    if (length <= 0 || literal.Length != length)
                    {
                        throw new InvalidDataException("补丁数据片段不完整。");
                    }
                    segments.Add(new PatchSegment(type, 0, length, literal));
                    total += length;
                }
                else
                {
                    throw new InvalidDataException("补丁包含未知片段类型。");
                }
            }
            if (stream.Position != stream.Length || total != targetLength)
            {
                throw new InvalidDataException("补丁长度校验失败。");
            }
            return new PatchPlan((int)originalLength, (int)targetLength, originalSha, targetSha, segments);
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or OverflowException or InvalidDataException)
        {
            throw new InstallerException(InstallFailureKind.PayloadInvalid, $"米哈游启动器精简补丁无效：{ex.Message}", ex);
        }
    }

    private static byte[] ApplyPatch(byte[] original, PatchPlan patch)
    {
        if (original.Length != patch.OriginalLength || !string.Equals(Sha256(original), patch.OriginalSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InstallerException(InstallFailureKind.MiHoYoPatchFailed, "当前米哈游启动器界面资源与补丁原始版本不一致。");
        }
        var target = new byte[patch.TargetLength];
        int position = 0;
        foreach (PatchSegment segment in patch.Segments)
        {
            if (segment.Type == 0)
            {
                Buffer.BlockCopy(original, (int)segment.SourceOffset, target, position, segment.Length);
            }
            else
            {
                Buffer.BlockCopy(segment.Literal!, 0, target, position, segment.Length);
            }
            position += segment.Length;
        }
        if (position != target.Length)
        {
            throw new InstallerException(InstallFailureKind.PayloadInvalid, "米哈游启动器精简补丁输出长度不符。");
        }
        return target;
    }

    private static string Sha256(byte[] data)
    {
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();
    }

    private sealed record PatchPlan(int OriginalLength, int TargetLength, string OriginalSha256, string TargetSha256, List<PatchSegment> Segments);

    private sealed record PatchSegment(byte Type, long SourceOffset, int Length, byte[]? Literal);

    private static void Report(IProgress<InstallProgress>? progress, int percent, string message)
    {
        progress?.Report(new InstallProgress(InstallStage.Applying, percent, message));
    }

    private static void Log(StreamWriter? log, string message)
    {
        try
        {
            log?.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
        }
        catch (Exception)
        {
        }
    }
}
