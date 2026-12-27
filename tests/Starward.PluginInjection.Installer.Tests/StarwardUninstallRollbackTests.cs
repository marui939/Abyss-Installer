using System.Security.Cryptography;
using System.Text;

namespace Starward.PluginInjection.Installer.Tests;

public sealed class StarwardUninstallRollbackTests
{
    [Fact]
    public void Incomplete_rollback_is_reported_with_failed_file_and_recoverable_backup()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        using var temp = new TempDirectory();
        string target = temp.Combine("Starward");
        Directory.CreateDirectory(target);
        byte[] official = Encoding.UTF8.GetBytes("official-version");
        byte[] injected = Encoding.UTF8.GetBytes("injected-version");
        byte[] marker = Encoding.UTF8.GetBytes("injected-marker");
        File.WriteAllText(Path.Combine(target, "Starward.exe"), "host");
        File.WriteAllBytes(Path.Combine(target, "Starward.dll"), injected);
        File.WriteAllBytes(Path.Combine(target, "Starward.PluginInjection.dll"), marker);
        PayloadManifest delta = Manifest("Starward.dll", injected);
        PayloadManifest officialManifest = Manifest("Starward.dll", official);
        PayloadManifest expected = Manifest("Starward.dll", injected, "Starward.PluginInjection.dll", marker);
        string workRoot = temp.Combine("work");
        string backup = Path.Combine(workRoot, "backups", "20260101-000000-test");
        Directory.CreateDirectory(backup);
        File.WriteAllBytes(Path.Combine(backup, "Starward.dll"), official);
        var options = new StarwardUninstallOptions
        {
            WorkRoot = workRoot,
            Hooks = new StarwardUninstallHooks
            {
                AfterApplyRestore = relative =>
                {
                    if (relative == "Starward.dll")
                    {
                        throw new IOException("注入的首次替换失败");
                    }
                },
                BeforeRollbackRestore = relative =>
                {
                    if (relative == "Starward.dll")
                    {
                        throw new IOException("回滚目标被占用");
                    }
                },
            },
        };

        InstallerException ex = Assert.Throws<InstallerException>(() =>
            StarwardInjectionMaintenance.Uninstall(target, delta, officialManifest, expected, options: options));

        Assert.Equal(InstallFailureKind.RollbackFailed, ex.Kind);
        Assert.False(ex.RolledBack);
        Assert.Contains("注入的首次替换失败", ex.Message);
        Assert.Contains("自动回滚未完整完成", ex.Message);
        Assert.Contains("Starward.dll", ex.Message);
        Assert.Contains("回滚目标被占用", ex.Message);
        Assert.Equal(official, File.ReadAllBytes(Path.Combine(target, "Starward.dll")));
        Assert.NotNull(ex.BackupDirectory);
        Assert.StartsWith(Path.Combine(workRoot, "uninstall-backups"), ex.BackupDirectory!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(injected, File.ReadAllBytes(Path.Combine(ex.BackupDirectory!, "Starward.dll")));
        Assert.Equal(marker, File.ReadAllBytes(Path.Combine(target, "Starward.PluginInjection.dll")));
    }

    [Fact]
    public void Successful_rollback_reports_rolled_back_and_restores_pre_uninstall_file()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        using var temp = new TempDirectory();
        string target = temp.Combine("Starward");
        Directory.CreateDirectory(target);
        byte[] official = Encoding.UTF8.GetBytes("official-version");
        byte[] injected = Encoding.UTF8.GetBytes("injected-version");
        byte[] marker = Encoding.UTF8.GetBytes("injected-marker");
        File.WriteAllText(Path.Combine(target, "Starward.exe"), "host");
        File.WriteAllBytes(Path.Combine(target, "Starward.dll"), injected);
        File.WriteAllBytes(Path.Combine(target, "Starward.PluginInjection.dll"), marker);
        PayloadManifest delta = Manifest("Starward.dll", injected);
        PayloadManifest officialManifest = Manifest("Starward.dll", official);
        PayloadManifest expected = Manifest("Starward.dll", injected, "Starward.PluginInjection.dll", marker);
        string workRoot = temp.Combine("work");
        string backup = Path.Combine(workRoot, "backups", "20260101-000000-test");
        Directory.CreateDirectory(backup);
        File.WriteAllBytes(Path.Combine(backup, "Starward.dll"), official);
        var options = new StarwardUninstallOptions
        {
            WorkRoot = workRoot,
            Hooks = new StarwardUninstallHooks
            {
                AfterApplyRestore = relative =>
                {
                    if (relative == "Starward.dll")
                    {
                        throw new IOException("注入的首次替换失败");
                    }
                },
            },
        };

        InstallerException ex = Assert.Throws<InstallerException>(() =>
            StarwardInjectionMaintenance.Uninstall(target, delta, officialManifest, expected, options: options));

        Assert.Equal(InstallFailureKind.Unknown, ex.Kind);
        Assert.True(ex.RolledBack);
        Assert.Contains("已完整回滚", ex.Message);
        Assert.Equal(injected, File.ReadAllBytes(Path.Combine(target, "Starward.dll")));
        Assert.NotNull(ex.BackupDirectory);
        Assert.Equal(injected, File.ReadAllBytes(Path.Combine(ex.BackupDirectory!, "Starward.dll")));
    }

    private static PayloadManifest Manifest(string path, byte[] data, string? secondPath = null, byte[]? secondData = null)
    {
        var files = new List<PayloadFileEntry>
        {
            new() { Path = path, Length = data.Length, Sha256 = Sha256(data) },
        };
        if (secondPath is not null && secondData is not null)
        {
            files.Add(new PayloadFileEntry { Path = secondPath, Length = secondData.Length, Sha256 = Sha256(secondData) });
        }
        return new PayloadManifest { SchemaVersion = 1, ProductVersion = "test", FileCount = files.Count, Files = files };
    }

    private static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}
