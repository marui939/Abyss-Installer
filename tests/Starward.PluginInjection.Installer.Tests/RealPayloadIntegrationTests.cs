using Starward.PluginInjection.Installer;

namespace Starward.PluginInjection.Installer.Tests;

public sealed class RealPayloadIntegrationTests
{
    [Fact]
    public void BundledDeltaPayload_ReconstructsEnhancedInstallFromOfficialBaseline_AndThenReportsAlreadyInstalled()
    {
        string repoRoot = TestData.FindRepoRoot() ?? throw new DirectoryNotFoundException("找不到 Starward 仓库根目录，无法运行真实载荷集成测试。");
        string packageDirectory = Path.Combine(repoRoot, "artifacts", "StarwardPluginInjectionInstaller", "package");
        string zipPath = Path.Combine(packageDirectory, "payload.zip");
        string manifestPath = Path.Combine(packageDirectory, "manifest.json");
        string expectedPath = Path.Combine(packageDirectory, "starward.expected.manifest.json");
        string finalRoot = Path.Combine(repoRoot, "artifacts", "Starward");
        string officialBackup = Path.Combine(repoRoot, "backups", "Starward-0.19.6-pre-plugin-injection");
        if (!File.Exists(zipPath) || !File.Exists(manifestPath) || !File.Exists(expectedPath) || !Directory.Exists(finalRoot) || !Directory.Exists(officialBackup))
        {
            throw new FileNotFoundException("真实载荷集成测试所需的发布产物、清单或官方基线备份不完整，请先运行 installer\\build-installer.ps1。");
        }
        PayloadPackage package = PayloadPackage.FromFiles(manifestPath, () => File.OpenRead(zipPath));
        PayloadManifest expected = PayloadPackage.ParseManifest(File.ReadAllText(expectedPath));
        Assert.Equal(package.Manifest.Files.Count, package.Manifest.Files.Count(x => x.Path != "Starward.PluginInjection.dll") + 1);
        Assert.True(package.Manifest.Files.Count is >= 24 and <= 64);
        Assert.Equal(823, expected.Files.Count);
        Assert.DoesNotContain(expected.Files, x => x.Path.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(package.Manifest.Files, x => x.Path == "Starward.PluginInjection.dll");
        Assert.Contains(package.Manifest.Files, x => x.Path == "Starward.dll");

        using var temp = new TempDirectory();
        string target = temp.Combine("ProgramFiles", "Starward");
        Directory.CreateDirectory(target);
        foreach (PayloadFileEntry file in expected.Files)
        {
            string relativeOs = file.Path.Replace('/', Path.DirectorySeparatorChar);
            string backup = Path.Combine(officialBackup, relativeOs);
            string finalFile = Path.Combine(finalRoot, relativeOs);
            string installed = Path.Combine(target, relativeOs);
            if (File.Exists(backup))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
                File.Copy(backup, installed);
            }
            else if (file.Path == "Starward.PluginInjection.dll")
            {
                continue;
            }
            else
            {
                Assert.True(File.Exists(finalFile), $"missing published file: {file.Path}");
                Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
                File.Copy(finalFile, installed);
            }
        }
        File.WriteAllText(Path.Combine(target, "Starward.Setup.exe"), "official-setup-preserve");
        string workRoot = temp.Combine("work");
        var progress = new RecordingProgress();
        var engine = new InstallerEngine(new InstallOptions
        {
            TargetDirectory = target,
            Payload = package,
            ExpectedManifest = expected,
            WorkRoot = workRoot,
            AllowVersionChange = true,
            IsStarwardRunning = () => false,
        });

        InstallResult first = engine.Run(progress);

        Assert.Equal(InstallOutcome.Installed, first.Outcome);
        Assert.Equal("0.19.6", first.InstalledVersion);
        Assert.Equal(1, first.AddedFiles);
        Assert.True(first.ChangedFiles >= 23 && first.ChangedFiles + first.AddedFiles <= package.Manifest.Files.Count);
        foreach (PayloadFileEntry file in expected.Files)
        {
            string installed = Path.Combine(target, file.Path.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(installed), $"missing installed file: {file.Path}");
            Assert.Equal(file.Length, new FileInfo(installed).Length);
            Assert.Equal(file.Sha256, TestData.Sha256File(installed));
        }
        Assert.Equal("official-setup-preserve", File.ReadAllText(Path.Combine(target, "Starward.Setup.exe")));
        Assert.NotNull(first.BackupDirectory);
        Assert.True(File.Exists(Path.Combine(first.BackupDirectory!, "Starward.exe")));
        Assert.True(File.Exists(Path.Combine(first.BackupDirectory!, "Starward.dll")));
        Assert.Equal(100, progress.Items[^1].Percent);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(workRoot, "staging")));

        InstallResult second = engine.Run();

        Assert.Equal(InstallOutcome.AlreadyInstalled, second.Outcome);
        Assert.Null(second.LogPath);
    }

    [Fact]
    public void BundledPluginSnapshot_InstallsFiveCurrentPluginsIntoDocumentsDirectory()
    {
        string repoRoot = TestData.FindRepoRoot() ?? throw new DirectoryNotFoundException("找不到 Starward 仓库根目录，无法运行真实载荷集成测试。");
        string packageDirectory = Path.Combine(repoRoot, "artifacts", "StarwardPluginInjectionInstaller", "package");
        string pluginZip = Path.Combine(packageDirectory, "plugins.zip");
        string pluginManifest = Path.Combine(packageDirectory, "plugins.manifest.json");
        if (!File.Exists(pluginZip) || !File.Exists(pluginManifest))
        {
            throw new FileNotFoundException("真实插件集成测试所需的 plugins.zip / plugins.manifest.json 不存在，请先运行 installer\\build-installer.ps1。");
        }
        PayloadPackage plugins = PayloadPackage.FromFiles(pluginManifest, () => File.OpenRead(pluginZip));
        Assert.Equal(12, plugins.Manifest.Files.Count);
        Assert.DoesNotContain(plugins.Manifest.Files, x => x.Path.EndsWith(".log", StringComparison.OrdinalIgnoreCase) || x.Path.EndsWith("uids.json", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(plugins.Manifest.Files, x => x.Path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || x.Path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) || x.Path.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(6, plugins.Manifest.Files.Count(x => x.Path.EndsWith("/config.ini", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains(plugins.Manifest.Files, x => x.Path == "FuFuPlugin/FufuLauncher.UnlockerIsland.dll");
        Assert.Contains(plugins.Manifest.Files, x => x.Path == "Autopickup/Autopickup.dll");
        Assert.Contains(plugins.Manifest.Files, x => x.Path == "Drop/Drop.dll.disabled");
        Assert.Contains(plugins.Manifest.Files, x => x.Path == "FPS/FPS.disabled");
        Assert.Contains(plugins.Manifest.Files, x => x.Path == "SkillCdDisplayPlugin/DisplayCD.dll");
        Assert.Contains(plugins.Manifest.Files, x => x.Path == "YuanShen-UnlockerLite/YuanShen-UnlockerLite.dll");

        using var temp = new TempDirectory();
        using var appTemp = new TempDirectory();
        string target = TestData.CreateBaselineTarget(temp);
        string pluginDirectory = temp.Combine("Documents", "Starward", "Plugins");
        var engine = new InstallerEngine(new InstallOptions
        {
            TargetDirectory = target,
            Payload = TestData.CreatePayload(appTemp).OpenPackage(),
            WorkRoot = temp.Combine("work"),
            IsStarwardRunning = () => false,
            PluginPayload = plugins,
            PluginDirectory = pluginDirectory,
        });

        InstallResult result = engine.Run();

        Assert.Equal(InstallOutcome.Installed, result.Outcome);
        Assert.Equal(12, result.AddedPluginFiles);
        Assert.Equal(["Autopickup", "Drop", "FPS", "FuFuPlugin", "SkillCdDisplayPlugin", "YuanShen-UnlockerLite"], result.InstalledPlugins.OrderBy(x => x));
        foreach (PayloadFileEntry file in plugins.Manifest.Files)
        {
            string installed = Path.Combine(pluginDirectory, file.Path.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(installed), $"missing bundled plugin: {file.Path}");
            Assert.Equal(file.Sha256, TestData.Sha256File(installed));
        }
        Assert.False(File.Exists(Path.Combine(pluginDirectory, "Drop", "README.md")));
        foreach (string config in Directory.EnumerateFiles(pluginDirectory, "config.ini", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(config);
            Assert.Contains("[General]", text);
            Assert.Contains("File = ", text);
            Assert.Contains("\nName =", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Description", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Developer", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("help =", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\n;", text);
            Assert.DoesNotContain("\r\n;", text);
        }
        string lightweightConfig = File.ReadAllText(Path.Combine(pluginDirectory, "YuanShen-UnlockerLite", "config.ini"));
        Assert.Contains("Name = FufuLauncher-Plugin", lightweightConfig);
        Assert.Contains("Name = 帧率解锁", lightweightConfig);
        Assert.Contains("Name = 目标帧率", lightweightConfig);
        Assert.Contains("Name = 视场角解锁", lightweightConfig);
        Assert.Contains("Name = 移除配队读条", lightweightConfig);
        Assert.DoesNotContain("Name = 原神轻量版", lightweightConfig);
        Assert.DoesNotContain("Name = YuanShen-UnlockerLite", lightweightConfig);
        Assert.False(File.Exists(Path.Combine(pluginDirectory, "FuFuPlugin", "heartbeat.log")));
        Assert.False(File.Exists(Path.Combine(pluginDirectory, "FuFuPlugin", "uids.json")));
        Assert.False(File.Exists(Path.Combine(pluginDirectory, "SkillCdDisplayPlugin", "DisplayCD.log")));
        Assert.Equal(InstallOutcome.AlreadyInstalled, engine.Run().Outcome);
    }

    [Fact]
    public void DifferentInstalledVersion_RequiresExplicitConfirmation()
    {
        string repoRoot = TestData.FindRepoRoot() ?? throw new DirectoryNotFoundException("找不到 Starward 仓库根目录，无法运行真实载荷集成测试。");
        string realExe = Path.Combine(repoRoot, "artifacts", "Starward", "Starward.exe");
        if (!File.Exists(realExe))
        {
            throw new FileNotFoundException("真实版本测试所需的 artifacts\\Starward\\Starward.exe 不存在，请先构建增强版 Starward。", realExe);
        }
        using var temp = new TempDirectory();
        var files = new Dictionary<string, byte[]> { ["Starward.dll"] = "new-core"u8.ToArray() };
        TestPayload payload = TestData.CreatePayload(temp, files, version: "0.20.0");
        string target = temp.Combine("ProgramFiles", "Starward");
        Directory.CreateDirectory(target);
        File.Copy(realExe, Path.Combine(target, "Starward.exe"));
        File.WriteAllText(Path.Combine(target, "Starward.dll"), "old-core");
        string workRoot = temp.Combine("work");

        InstallerException ex = Assert.Throws<InstallerException>(() => TestData.CreateEngine(payload, target, workRoot).Run());

        Assert.Equal(InstallFailureKind.VersionMismatch, ex.Kind);
        Assert.Equal("old-core", File.ReadAllText(Path.Combine(target, "Starward.dll")));
        Assert.False(Directory.Exists(workRoot));

        InstallResult confirmed = TestData.CreateEngine(payload, target, workRoot, allowVersionChange: true).Run();

        Assert.Equal(InstallOutcome.Installed, confirmed.Outcome);
        Assert.Equal("0.19.6", confirmed.PreviousVersion);
        Assert.Equal("0.20.0", confirmed.InstalledVersion);
        Assert.Equal("new-core", File.ReadAllText(Path.Combine(target, "Starward.dll")));
    }
}
