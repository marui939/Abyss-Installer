using Microsoft.Win32;
using System.Security.Cryptography;
using Starward.PluginInjection;

namespace Starward.PluginInjection.Installer.Abyss;

internal sealed class AbyssServiceDeployResult
{
    public required string ServiceExecutablePath { get; init; }

    public required string ProtocolName { get; init; }

    public required bool AutostartRegistered { get; init; }
}

internal static class AbyssServiceDeployment
{
    private const string RunValueName = "AbyssLauncherInjector";

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private const string ProtocolKeyPath = @"Software\Classes\abyss-injector";

    private const string SettingsProtocolKeyPath = @"Software\Classes\abyss-settings";

    public static string ServiceDirectory => AbyssProgramData.ServiceDirectory;

    public static string ServiceExecutablePath => Path.Combine(ServiceDirectory, "AbyssInjector.exe");

    private static string LegacyServiceExecutablePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AbyssLauncher", "AbyssInjector.exe");

    public static string LocalRunResultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AbyssLauncher", "run", "last-injection.json");

    public static bool NeedsRefresh()
    {
        return NeedsRefresh(Environment.ProcessPath, ServiceExecutablePath);
    }

    public static bool NeedsRefresh(string? sourceExe, string? deployedExe)
    {
        if (string.IsNullOrWhiteSpace(sourceExe) || string.IsNullOrWhiteSpace(deployedExe) || !File.Exists(deployedExe))
        {
            return false;
        }
        try
        {
            return !FileHash(sourceExe).Equals(FileHash(deployedExe), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static string FileHash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 131072, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static AbyssServiceDeployResult EnsureInstalled(IProgress<InstallProgress>? progress = null)
    {
        string sourceExe = Environment.ProcessPath ?? throw new InstallerException(InstallFailureKind.InjectorServiceFailed, "无法确定深渊安装器自身位置，不能部署按需注入服务。");
        string targetExe = ServiceExecutablePath;
        ProtocolSnapshot previousProtocol = SnapshotProtocol(ProtocolKeyPath);
        ProtocolSnapshot previousSettingsProtocol = SnapshotProtocol(SettingsProtocolKeyPath);
        bool targetExisted = File.Exists(targetExe);
        string? temp = null;
        string? backup = null;
        bool applied = false;
        try
        {
            Report(progress, 5, "正在停止旧的注入服务…");
            StopExistingService(targetExe, LegacyServiceExecutablePath);
            InstallerPathSafety.EnsureNoReparsePoints(ServiceDirectory);
            AbyssProgramData.EnsureRoot();
            AbyssProgramData.EnsureProtectedDirectory(ServiceDirectory, allowUsersRead: true);
            if (targetExisted)
            {
                backup = $"{targetExe}.{Guid.NewGuid():N}.bak";
                File.Copy(targetExe, backup, overwrite: false);
            }
            temp = $"{targetExe}.{Guid.NewGuid():N}.new";
            Report(progress, 20, "正在部署按需注入服务…");
            using (var source = new FileStream(sourceExe, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var destination = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(destination);
                destination.Flush(flushToDisk: true);
            }
            if (new FileInfo(temp).Length != new FileInfo(sourceExe).Length)
            {
                throw new IOException("后台注入服务文件复制不完整。");
            }
            File.Move(temp, targetExe, overwrite: true);
            temp = null;
            applied = true;
            AbyssProgramData.ProtectFile(targetExe, allowUsersRead: true);

            Report(progress, 50, "正在移除开机自启动…");
            using (RegistryKey? runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true))
            {
                runKey?.DeleteValue(RunValueName, throwOnMissingValue: false);
            }

            Report(progress, 75, "正在注册启动器按需唤醒协议…");
            RegisterProtocol(ProtocolKeyPath, "URL:Abyss Suspended Launch Broker Protocol", targetExe, "--injector-service --launch-suspended");
            RegisterProtocol(SettingsProtocolKeyPath, "URL:Abyss Settings Agent Protocol", targetExe, "--injector-service");
            TryDeleteLegacyServiceFiles();
            if (backup is not null)
            {
                try { File.Delete(backup); } catch (Exception) { }
                backup = null;
            }
            Report(progress, 100, "按需注入器与设置代理已部署。");
            return new AbyssServiceDeployResult { ServiceExecutablePath = targetExe, ProtocolName = "abyss-injector", AutostartRegistered = false };
        }
        catch (Exception ex)
        {
            if (temp is not null)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { }
            }
            bool rollbackOk = true;
            string rollbackNote = "";
            if (applied)
            {
                try
                {
                    if (targetExisted)
                    {
                        if (backup is not null && File.Exists(backup))
                        {
                            File.Move(backup, targetExe, overwrite: true);
                            backup = null;
                        }
                        else
                        {
                            rollbackOk = false;
                            rollbackNote = "；旧服务备份缺失，无法恢复原组件";
                        }
                    }
                    else if (File.Exists(targetExe))
                    {
                        File.Delete(targetExe);
                    }
                }
                catch (Exception restoreException)
                {
                    rollbackOk = false;
                    rollbackNote = $"；旧服务恢复失败：{restoreException.Message}";
                    if (backup is not null)
                    {
                        rollbackNote += $"，备份保留在 {backup}";
                    }
                }
            }
            if (backup is not null && rollbackOk)
            {
                try { if (File.Exists(backup)) File.Delete(backup); } catch (Exception) { }
            }
            string restoreNote = RestoreProtocol(ProtocolKeyPath, previousProtocol) & RestoreProtocol(SettingsProtocolKeyPath, previousSettingsProtocol)
                ? ""
                : "；旧协议注册未能完整恢复";
            if (ex is InstallerException && string.IsNullOrEmpty(restoreNote) && string.IsNullOrEmpty(rollbackNote))
            {
                throw;
            }
            throw new InstallerException(InstallFailureKind.InjectorServiceFailed, $"按需注入器部署失败：{ex.Message}{restoreNote}{rollbackNote}", ex);
        }
    }

    private sealed record ProtocolSnapshot(bool Existed, string? Description, string? UrlProtocol, string? DefaultIcon, string? Command);

    private static ProtocolSnapshot SnapshotProtocol(string keyPath)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(keyPath);
        if (key is null)
        {
            return new ProtocolSnapshot(false, null, null, null, null);
        }
        using RegistryKey? icon = key.OpenSubKey("DefaultIcon");
        using RegistryKey? command = key.OpenSubKey(@"shell\open\command");
        return new ProtocolSnapshot(
            true,
            key.GetValue("") as string,
            key.GetValue("URL Protocol") as string,
            icon?.GetValue("") as string,
            command?.GetValue("") as string);
    }

    private static bool RestoreProtocol(string keyPath, ProtocolSnapshot snapshot)
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
            if (!snapshot.Existed)
            {
                return true;
            }
            using RegistryKey protocolKey = Registry.CurrentUser.CreateSubKey(keyPath, writable: true);
            if (snapshot.Description is not null)
            {
                protocolKey.SetValue("", snapshot.Description, RegistryValueKind.String);
            }
            if (snapshot.UrlProtocol is not null)
            {
                protocolKey.SetValue("URL Protocol", "", RegistryValueKind.String);
            }
            if (snapshot.DefaultIcon is not null)
            {
                using RegistryKey iconKey = protocolKey.CreateSubKey("DefaultIcon", writable: true);
                iconKey.SetValue("", snapshot.DefaultIcon, RegistryValueKind.String);
            }
            if (snapshot.Command is not null)
            {
                using RegistryKey commandKey = protocolKey.CreateSubKey(@"shell\open\command", writable: true);
                commandKey.SetValue("", snapshot.Command, RegistryValueKind.String);
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void RegisterProtocol(string keyPath, string description, string targetExe, string arguments)
    {
        Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
        using RegistryKey protocolKey = Registry.CurrentUser.CreateSubKey(keyPath, writable: true);
        protocolKey.SetValue("", description, RegistryValueKind.String);
        protocolKey.SetValue("URL Protocol", "", RegistryValueKind.String);
        using (RegistryKey iconKey = protocolKey.CreateSubKey("DefaultIcon", writable: true))
        {
            iconKey.SetValue("", $"\"{targetExe}\",0", RegistryValueKind.String);
        }
        using RegistryKey commandKey = protocolKey.CreateSubKey(@"shell\open\command", writable: true);
        commandKey.SetValue("", $"\"{targetExe}\" {arguments}", RegistryValueKind.String);
    }

    public static bool RemoveInstalledComponents()
    {
        string targetExe = ServiceExecutablePath;
        string legacyTargetExe = LegacyServiceExecutablePath;
        StopExistingService(targetExe, legacyTargetExe);
        using (RegistryKey? runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true))
        {
            runKey?.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
        Registry.CurrentUser.DeleteSubKeyTree(ProtocolKeyPath, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(SettingsProtocolKeyPath, throwOnMissingSubKey: false);
        foreach (string target in new[] { targetExe, legacyTargetExe })
        {
            foreach (string suffix in new[] { "", ".new" })
            {
                string file = target + suffix;
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            string? directory = Path.GetDirectoryName(target);
            if (directory is not null && Directory.Exists(directory))
            {
                foreach (string pattern in new[] { "AbyssInjector.exe.*.new", "AbyssInjector.exe.*.bak", "AbyssInjector.exe.new" })
                {
                    foreach (string leftover in Directory.EnumerateFiles(directory, pattern))
                    {
                        try { File.Delete(leftover); } catch (Exception) { }
                    }
                }
            }
            try
            {
                if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory!).Any())
                {
                    Directory.Delete(directory!);
                }
            }
            catch (Exception)
            {
            }
        }
        foreach (string result in new[] { LocalRunResultPath, Path.Combine(ServiceDirectory, "run", "last-injection.json") })
        {
            try
            {
                if (File.Exists(result))
                {
                    File.Delete(result);
                }
            }
            catch (Exception)
            {
            }
        }
        return !File.Exists(targetExe);
    }

    private static void TryDeleteLegacyServiceFiles()
    {
        string legacyTargetExe = LegacyServiceExecutablePath;
        foreach (string file in new[] { legacyTargetExe, legacyTargetExe + ".new" })
        {
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch (Exception)
            {
            }
        }
    }

    private static void StopExistingService(params string[] targetPaths)
    {
        _ = ScopedProcessStopper.StopProcessesAtPaths("AbyssInjector", targetPaths);
    }

    private static void Report(IProgress<InstallProgress>? progress, int percent, string message)
    {
        progress?.Report(new InstallProgress(InstallStage.Applying, percent, message));
    }
}
