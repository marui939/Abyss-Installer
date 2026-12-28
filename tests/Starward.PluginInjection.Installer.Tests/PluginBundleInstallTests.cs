using System.Text;
using Starward.PluginInjection.Installer;

namespace Starward.PluginInjection.Installer.Tests;

public sealed class PluginBundleInstallTests
{
    private static readonly string[] BundledFolders = ["FuFuPlugin", "Autopickup", "Drop", "FPS", "SkillCdDisplayPlugin"];

    [Fact]
    public void FreshInstall_PlacesBundledPluginsInNewDefaultDirectory()
    {
        using var temp = new TempDirectory();
        using var pluginTemp = new TempDirectory();
        TestPayload app = TestData.CreatePayload(temp);
        TestPayload plugins = TestData.CreatePayload(pluginTemp, TestData.PluginFiles);
        string target = TestData.CreateBaselineTarget(temp);
        string workRoot = temp.Combine("work");
        string pluginDirectory = temp.Combine("Documents", "Starward", "Plugins");

        InstallResult result = TestData.CreateEngine(app, target, workRoot, plugins: plugins, pluginDirectory: pluginDirectory).Run();

        Assert.Equal(InstallOutcome.Installed, result.Outcome);
        Assert.Equal(pluginDirectory, result.PluginDirectory);
        Assert.Equal(11, result.AddedPluginFiles);
        Assert.Equal(BundledFolders.OrderBy(x => x), result.InstalledPlugins.OrderBy(x => x));
        Assert.Empty(result.PreservedPlugins);
        foreach (KeyValuePair<string, byte[]> file in TestData.PluginFiles)
        {
            string destination = Path.Combine(pluginDirectory, file.Key.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(destination), $"missing bundled plugin file {file.Key}");
            Assert.Equal(TestData.Sha256(file.Value), TestData.Sha256File(destination));
        }
        Assert.Empty(Directory.GetFiles(pluginDirectory, "*.log", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(pluginDirectory, "uids.json", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(workRoot, "staging")));
        Assert.NotNull(result.LogPath);

        InstallResult second = TestData.CreateEngine(app, target, workRoot, plugins: plugins, pluginDirectory: pluginDirectory).Run();

        Assert.Equal(InstallOutcome.AlreadyInstalled, second.Outcome);
        Assert.Equal(0, second.AddedPluginFiles);
        Assert.Empty(second.InstalledPlugins);
        Assert.Equal(BundledFolders.OrderBy(x => x), second.PreservedPlugins.OrderBy(x => x));
        Assert.Null(second.LogPath);
    }

    [Fact]
    public void ExistingPluginFoldersAndConfigs_ArePreserved_WhileMissingPluginsAreInstalled()
    {
        using var temp = new TempDirectory();
        using var pluginTemp = new TempDirectory();
        TestPayload app = TestData.CreatePayload(temp);
        TestPayload plugins = TestData.CreatePayload(pluginTemp, TestData.PluginFiles);
        string target = TestData.CreateBaselineTarget(temp);
        string pluginDirectory = temp.Combine("Documents", "Starward", "Plugins");
        string existingMain = Path.Combine(pluginDirectory, "FuFuPlugin");
        Directory.CreateDirectory(existingMain);
        File.WriteAllText(Path.Combine(existingMain, "config.ini"), "user-custom-main-config");
        File.WriteAllText(Path.Combine(existingMain, "FufuLauncher.UnlockerIsland.dll"), "user-existing-main-dll");

        InstallResult result = TestData.CreateEngine(app, target, temp.Combine("work"), plugins: plugins, pluginDirectory: pluginDirectory).Run();

        Assert.Equal(InstallOutcome.Installed, result.Outcome);
        Assert.Equal(9, result.AddedPluginFiles);
        Assert.Equal(["FuFuPlugin"], result.PreservedPlugins);
        Assert.Equal(["Autopickup", "Drop", "FPS", "SkillCdDisplayPlugin"], result.InstalledPlugins.OrderBy(x => x));
        Assert.Equal("user-custom-main-config", File.ReadAllText(Path.Combine(existingMain, "config.ini")));
        Assert.Equal("user-existing-main-dll", File.ReadAllText(Path.Combine(existingMain, "FufuLauncher.UnlockerIsland.dll")));
        Assert.False(File.Exists(Path.Combine(existingMain, "heartbeat.log")));
        Assert.Equal("bundled-autopickup-dll", File.ReadAllText(Path.Combine(pluginDirectory, "Autopickup", "Autopickup.dll")));
        Assert.True(File.Exists(Path.Combine(pluginDirectory, "Drop", "Drop.dll.disabled")));
        Assert.True(File.Exists(Path.Combine(pluginDirectory, "FPS", "FPS.disabled")));
    }

    [Fact]
    public void ExistingLegacyPluginConfig_GetsGameVersionRuleMigrated_AndPreservesUserOptions()
    {
        using var temp = new TempDirectory();
        using var pluginTemp = new TempDirectory();
        TestPayload app = TestData.CreatePayload(temp);
        TestPayload plugins = TestData.CreatePayload(pluginTemp, new Dictionary<string, byte[]>
        {
            ["FuFuPlugin/config.ini"] = Encoding.UTF8.GetBytes("[General]\r\nName = FufuLauncher-Plugin\r\nFile = FufuLauncher.UnlockerIsland.dll\r\nGameVersion = 7.3\r\n\r\n[FpsUnlock]\r\nName = 解锁帧率限制\r\nType = bool\r\nValue = 1\r\n"),
            ["FuFuPlugin/FufuLauncher.UnlockerIsland.dll"] = Encoding.UTF8.GetBytes("bundled-main-dll"),
        });
        string target = TestData.CreateBaselineTarget(temp);
        string workRoot = temp.Combine("work");
        TestData.CreateEngine(app, target, workRoot).Run();
        string pluginDirectory = temp.Combine("Documents", "Starward", "Plugins");
        string mainDirectory = Path.Combine(pluginDirectory, "FuFuPlugin");
        Directory.CreateDirectory(mainDirectory);
        string configPath = Path.Combine(mainDirectory, "config.ini");
        File.WriteAllText(configPath, "\uFEFF[General]\r\nName = 我的自定义主插件\r\nFile = FufuLauncher.UnlockerIsland.dll\r\n\r\n[FpsUnlock]\r\nName = 解锁帧率限制\r\nType = bool\r\nValue = 1\r\n", new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(mainDirectory, "FufuLauncher.UnlockerIsland.dll"), "user-existing-main-dll");

        InstallResult result = TestData.CreateEngine(app, target, workRoot, plugins: plugins, pluginDirectory: pluginDirectory).Run();

        Assert.Equal(InstallOutcome.Installed, result.Outcome);
        Assert.Equal(["FuFuPlugin"], result.PreservedPlugins);
        Assert.Equal(0, result.AddedPluginFiles);
        string migrated = File.ReadAllText(configPath);
        Assert.Contains("GameVersion = 7.3", migrated);
        Assert.Contains("Name = 我的自定义主插件", migrated);
        Assert.DoesNotContain("Name = FufuLauncher-Plugin", migrated);
        Assert.Contains("Value = 1", migrated);
        Assert.Equal("user-existing-main-dll", File.ReadAllText(Path.Combine(mainDirectory, "FufuLauncher.UnlockerIsland.dll")));
        Assert.Equal(InstallOutcome.AlreadyInstalled, TestData.CreateEngine(app, target, workRoot, plugins: plugins, pluginDirectory: pluginDirectory).Run().Outcome);
    }

    [Fact]
    public void ExistingLegacySanitizedPluginConfig_GetsMissingChineseNamesAndRule_PreservingValues()
    {
        using var temp = new TempDirectory();
        using var pluginTemp = new TempDirectory();
        TestPayload app = TestData.CreatePayload(temp);
        TestPayload plugins = TestData.CreatePayload(pluginTemp, new Dictionary<string, byte[]>
        {
            ["FuFuPlugin/config.ini"] = Encoding.UTF8.GetBytes("[General]\r\nName = FufuLauncher-Plugin\r\nFile = FufuLauncher.UnlockerIsland.dll\r\nGameVersion = 7.3\r\n\r\n[FpsUnlock]\r\nName = 解锁帧率限制\r\nType = bool\r\nValue = 1\r\n\r\n[TargetFps]\r\nName = 目标帧率\r\nType = int\r\nValue = 1000\r\n"),
            ["FuFuPlugin/FufuLauncher.UnlockerIsland.dll"] = Encoding.UTF8.GetBytes("bundled-main-dll"),
        });
        string target = TestData.CreateBaselineTarget(temp);
        string workRoot = temp.Combine("work");
        TestData.CreateEngine(app, target, workRoot).Run();
        string pluginDirectory = temp.Combine("Documents", "Starward", "Plugins");
        string mainDirectory = Path.Combine(pluginDirectory, "FuFuPlugin");
        Directory.CreateDirectory(mainDirectory);
        string configPath = Path.Combine(mainDirectory, "config.ini");
        File.WriteAllText(configPath, "\uFEFF[General]\r\nFile = FufuLauncher.UnlockerIsland.dll\r\n\r\n[FpsUnlock]\r\nType = bool\r\nValue = 0\r\n\r\n[TargetFps]\r\nType = int\r\nValue = 120\r\n", new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(mainDirectory, "FufuLauncher.UnlockerIsland.dll"), "user-existing-main-dll");

        InstallResult result = TestData.CreateEngine(app, target, workRoot, plugins: plugins, pluginDirectory: pluginDirectory).Run();

        Assert.Equal(InstallOutcome.Installed, result.Outcome);
        Assert.Equal(["FuFuPlugin"], result.PreservedPlugins);
        string migrated = File.ReadAllText(configPath);
        Assert.Contains("Name = FufuLauncher-Plugin", migrated);
        Assert.Contains("GameVersion = 7.3", migrated);
        Assert.Contains("[FpsUnlock]\r\nName = 解锁帧率限制\r\nType = bool\r\nValue = 0", migrated);
        Assert.Contains("[TargetFps]\r\nName = 目标帧率\r\nType = int\r\nValue = 120", migrated);
        Assert.Equal(3, migrated.Split("Name = ").Length - 1);
        Assert.Equal("user-existing-main-dll", File.ReadAllText(Path.Combine(mainDirectory, "FufuLauncher.UnlockerIsland.dll")));
        Assert.Equal(InstallOutcome.AlreadyInstalled, TestData.CreateEngine(app, target, workRoot, plugins: plugins, pluginDirectory: pluginDirectory).Run().Outcome);
    }

    [Fact]
    public void MissingPluginsOnly_CanBeInstalledWhileStarwardIsRunning()
    {
        using var temp = new TempDirectory();
        using var pluginTemp = new TempDirectory();
        TestPayload app = TestData.CreatePayload(temp);
        TestPayload plugins = TestData.CreatePayload(pluginTemp, TestData.PluginFiles);
        string target = TestData.CreateBaselineTarget(temp);
        string workRoot = temp.Combine("work");
        TestData.CreateEngine(app, target, workRoot).Run();
        string pluginDirectory = temp.Combine("Documents", "Starward", "Plugins");

        InstallResult result = TestData.CreateEngine(app, target, workRoot, running: () => true, plugins: plugins, pluginDirectory: pluginDirectory).Run();

        Assert.Equal(InstallOutcome.Installed, result.Outcome);
        Assert.Equal(0, result.ChangedFiles);
        Assert.Equal(0, result.AddedFiles);
        Assert.Equal(11, result.AddedPluginFiles);
        Assert.Equal(BundledFolders.OrderBy(x => x), result.InstalledPlugins.OrderBy(x => x));
        Assert.Equal(InstallOutcome.AlreadyInstalled, TestData.CreateEngine(app, target, workRoot, running: () => true, plugins: plugins, pluginDirectory: pluginDirectory).Run().Outcome);
    }

    [Fact]
    public void FailureDuringPluginCopy_RollsBackStarwardAndAlreadyAddedPlugins()
    {
        using var temp = new TempDirectory();
        using var pluginTemp = new TempDirectory();
        TestPayload app = TestData.CreatePayload(temp);
        TestPayload plugins = TestData.CreatePayload(pluginTemp, TestData.PluginFiles);
        string target = TestData.CreateBaselineTarget(temp);
        string workRoot = temp.Combine("work");
        string pluginDirectory = temp.Combine("Documents", "Starward", "Plugins");
        string blockerDirectory = Path.Combine(pluginDirectory, "SkillCdDisplayPlugin", "DisplayCD.dll");
        int checks = 0;
        bool SabotageSecondCheck()
        {
            checks++;
            if (checks == 2)
            {
                Directory.CreateDirectory(blockerDirectory);
                File.WriteAllText(Path.Combine(blockerDirectory, "blocker.txt"), "test obstruction");
            }
            return false;
        }

        InstallerException ex = Assert.Throws<InstallerException>(() => TestData.CreateEngine(app, target, workRoot, running: SabotageSecondCheck, plugins: plugins, pluginDirectory: pluginDirectory).Run());

        Assert.Equal(2, checks);
        Assert.Equal(InstallFailureKind.PluginInstallFailed, ex.Kind);
        Assert.True(ex.RolledBack);
        Assert.Equal("old-starward-exe", File.ReadAllText(Path.Combine(target, "Starward.exe")));
        Assert.Equal("old-starward-core", File.ReadAllText(Path.Combine(target, "Starward.dll")));
        Assert.False(File.Exists(Path.Combine(target, "Starward.PluginInjection.dll")));
        Assert.False(File.Exists(Path.Combine(target, "zh-CN", "Starward.Language.resources.dll")));
        string[] remainingPluginFiles = Directory.GetFiles(pluginDirectory, "*", SearchOption.AllDirectories);
        Assert.Equal([Path.Combine(blockerDirectory, "blocker.txt")], remainingPluginFiles);
        Assert.NotNull(ex.LogPath);
        Assert.True(File.Exists(ex.LogPath));
        Assert.NotNull(ex.BackupDirectory);
        Assert.Equal("old-starward-core", File.ReadAllText(Path.Combine(ex.BackupDirectory!, "Starward.dll")));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(workRoot, "staging")));
    }

    [Fact]
    public void PluginDestinationOccupiedByFile_FailsBeforeStarwardIsChanged()
    {
        using var temp = new TempDirectory();
        using var pluginTemp = new TempDirectory();
        TestPayload app = TestData.CreatePayload(temp);
        TestPayload plugins = TestData.CreatePayload(pluginTemp, TestData.PluginFiles);
        string target = TestData.CreateBaselineTarget(temp);
        string pluginDirectory = temp.Combine("Documents", "Starward", "Plugins");
        Directory.CreateDirectory(Path.GetDirectoryName(pluginDirectory)!);
        File.WriteAllText(pluginDirectory, "not a directory");
        string workRoot = temp.Combine("work");

        InstallerException ex = Assert.Throws<InstallerException>(() => TestData.CreateEngine(app, target, workRoot, plugins: plugins, pluginDirectory: pluginDirectory).Run());

        Assert.Equal(InstallFailureKind.PluginInstallFailed, ex.Kind);
        Assert.True(ex.RolledBack);
        Assert.Null(ex.LogPath);
        Assert.False(Directory.Exists(workRoot));
        Assert.Equal("old-starward-core", File.ReadAllText(Path.Combine(target, "Starward.dll")));
        Assert.False(File.Exists(Path.Combine(target, "Starward.PluginInjection.dll")));
        Assert.Equal("not a directory", File.ReadAllText(pluginDirectory));
    }
}
