using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Starward.PluginInjection.Installer;

namespace Starward.PluginInjection.Installer.Tests;

public sealed class MiHoYoInstallerTests
{
    private const string Version = "1.20.1.392";
    private const string RelativeTarget = Version + "/resources/feapp.dat";
    private static readonly byte[] OriginalContent = Encoding.UTF8.GetBytes("original-feapp");
    private static readonly byte[] PatchedContent = Encoding.UTF8.GetBytes("original-feapp-patched");

    private static byte[] CreatePatch(byte[] original, byte[] target, byte[]? literalSuffix = null)
    {
        byte[] suffix = literalSuffix ?? target[original.Length..];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(new byte[] { 0x41, 0x42, 0x50, 0x46, 0x31, 0x00 });
        writer.Write((ulong)original.Length);
        writer.Write((ulong)target.Length);
        writer.Write(SHA256.HashData(original));
        writer.Write(SHA256.HashData(target));
        writer.Write((uint)2);
        writer.Write((byte)0);
        writer.Write((ulong)0);
        writer.Write((uint)original.Length);
        writer.Write((byte)1);
        writer.Write((uint)suffix.Length);
        writer.Write(suffix);
        writer.Flush();
        return stream.ToArray();
    }

    private static (TempDirectory Temp, byte[] Patch, string InstallDir, string WorkRoot) Setup(bool withHyp = true, bool corruptPatch = false, bool modifiedInstalled = false)
    {
        var temp = new TempDirectory();
        byte[] patch = CreatePatch(OriginalContent, PatchedContent);
        if (corruptPatch)
        {
            patch[^1] ^= 0x7F;
        }
        string install = temp.Combine("miHoYo Launcher");
        string resources = Path.Combine(install, Version, "resources");
        Directory.CreateDirectory(resources);
        File.WriteAllBytes(Path.Combine(resources, "feapp.dat"), modifiedInstalled ? Encoding.UTF8.GetBytes("different-original") : OriginalContent);
        if (withHyp)
        {
            File.WriteAllText(Path.Combine(install, Version, "HYP.exe"), "fake-host");
        }
        File.WriteAllText(Path.Combine(install, "launcher.exe"), "fake-launcher");
        return (temp, patch, install, temp.Combine("work"));
    }

    private static MiHoYoLauncherInstaller CreateEngine(byte[] patch, string installDir, string workRoot, Func<bool>? running = null)
    {
        return new MiHoYoLauncherInstaller(new MiHoYoInstallOptions
        {
            InstallDirectory = installDir,
            PatchData = patch,
            WorkRoot = workRoot,
            IsLauncherRunning = running ?? (() => false),
        });
    }

    [Fact]
    public void FreshPatch_AppliesCompactPatch_BacksUpOriginal_AndSecondRunIsIdempotent()
    {
        var (temp, patch, install, work) = Setup();
        using (temp)
        {
            var progress = new RecordingProgress();
            MiHoYoPatchResult first = CreateEngine(patch, install, work).Run(progress);

            Assert.Equal(MiHoYoPatchOutcome.Installed, first.Outcome);
            Assert.Equal(Version, first.Version);
            string target = Path.Combine(install, Version, "resources", "feapp.dat");
            Assert.Equal(first.TargetFilePath, target);
            Assert.Equal(TestData.Sha256(PatchedContent), TestData.Sha256File(target));
            Assert.NotNull(first.BackupFilePath);
            Assert.True(File.Exists(first.BackupFilePath!));
            Assert.Equal(OriginalContent, File.ReadAllBytes(first.BackupFilePath!));
            Assert.NotNull(first.LogPath);
            Assert.True(File.Exists(first.LogPath!));
            Assert.Equal("fake-host", File.ReadAllText(Path.Combine(install, Version, "HYP.exe")));
            Assert.Equal("fake-launcher", File.ReadAllText(Path.Combine(install, "launcher.exe")));
            Assert.Equal(100, progress.Items[^1].Percent);
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(work, "staging")));
            Assert.DoesNotContain(Directory.GetFiles(Path.Combine(install, Version, "resources")), x => x.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));

            DateTime timestamp = File.GetLastWriteTimeUtc(target);
            MiHoYoPatchResult second = CreateEngine(patch, install, work).Run();

            Assert.Equal(MiHoYoPatchOutcome.AlreadyPatched, second.Outcome);
            Assert.Null(second.LogPath);
            Assert.Null(second.BackupFilePath);
            Assert.Equal(timestamp, File.GetLastWriteTimeUtc(target));
            Assert.Single(Directory.GetDirectories(Path.Combine(work, "backups")));
        }
    }

    [Fact]
    public void RunningLauncher_FailsBeforeChangingTarget()
    {
        var (temp, patch, install, work) = Setup();
        using (temp)
        {
            InstallerException ex = Assert.Throws<InstallerException>(() => CreateEngine(patch, install, work, () => true).Run());

            Assert.Equal(InstallFailureKind.MiHoYoRunning, ex.Kind);
            Assert.True(ex.RolledBack);
            Assert.Equal(OriginalContent, File.ReadAllBytes(Path.Combine(install, Version, "resources", "feapp.dat")));
            Assert.False(Directory.Exists(work));
        }
    }

    [Fact]
    public void UnsupportedVersion_FailsWithoutWritingAnything()
    {
        var (temp, patch, install, work) = Setup(withHyp: true);
        using (temp)
        {
            string otherVersion = Path.Combine(install, "1.21.0.1");
            Directory.CreateDirectory(Path.Combine(otherVersion, "resources"));
            File.WriteAllText(Path.Combine(otherVersion, "resources", "feapp.dat"), "new-version-feapp");
            File.WriteAllText(Path.Combine(otherVersion, "HYP.exe"), "new-host");
            Directory.Delete(Path.Combine(install, Version), recursive: true);

            InstallerException ex = Assert.Throws<InstallerException>(() => CreateEngine(patch, install, work).Run());

            Assert.Equal(InstallFailureKind.MiHoYoUnsupportedVersion, ex.Kind);
            Assert.True(ex.RolledBack);
            Assert.Equal("new-version-feapp", File.ReadAllText(Path.Combine(otherVersion, "resources", "feapp.dat")));
            Assert.False(Directory.Exists(work));
        }
    }

    [Fact]
    public void OlderAbyssPatchedResource_IsRecognizedAndPreservedWithoutReapplyingPatch()
    {
        var (temp, patch, install, work) = Setup();
        using (temp)
        {
            string target = Path.Combine(install, Version, "resources", "feapp.dat");
            using var memory = new MemoryStream();
            using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (string name in new[] { "index.html", "abyss-injection.js", "abyss-injection.css" })
                {
                    using Stream entry = archive.CreateEntry(name).Open();
                    entry.Write("legacy-marker"u8);
                }
            }
            byte[] legacyBytes = memory.ToArray();
            File.WriteAllBytes(target, legacyBytes);

            MiHoYoPatchResult result = CreateEngine(patch, install, work).Run();

            Assert.Equal(MiHoYoPatchOutcome.LegacyPatched, result.Outcome);
            Assert.Equal(Version, result.Version);
            Assert.Equal(legacyBytes, File.ReadAllBytes(target));
            Assert.Null(result.LogPath);
            Assert.Null(result.BackupFilePath);
            Assert.False(Directory.Exists(work));
        }
    }

    [Fact]
    public void UnknownInstalledContent_IsRejectedBeforeTargetIsTouched()
    {
        var (temp, patch, install, work) = Setup(modifiedInstalled: true);
        using (temp)
        {
            InstallerException ex = Assert.Throws<InstallerException>(() => CreateEngine(patch, install, work).Run());

            Assert.Equal(InstallFailureKind.MiHoYoPatchFailed, ex.Kind);
            Assert.True(ex.RolledBack);
            Assert.Equal("different-original", File.ReadAllText(Path.Combine(install, Version, "resources", "feapp.dat")));
            Assert.False(Directory.Exists(work));
        }
    }

    [Fact]
    public void CorruptedPatch_IsRejectedBeforeTargetIsTouched()
    {
        var (temp, patch, install, work) = Setup(corruptPatch: true);
        using (temp)
        {
            InstallerException ex = Assert.Throws<InstallerException>(() => CreateEngine(patch, install, work).Run());

            Assert.Equal(InstallFailureKind.PayloadInvalid, ex.Kind);
            Assert.True(ex.RolledBack);
            Assert.Equal(OriginalContent, File.ReadAllBytes(Path.Combine(install, Version, "resources", "feapp.dat")));
            Assert.False(Directory.Exists(Path.Combine(work, "staging")));
            Assert.False(Directory.Exists(Path.Combine(work, "backups")));
        }
    }

    [Fact]
    public void Locator_ResolvesNewestVersionDirectory()
    {
        var (temp, _, install, _) = Setup();
        using (temp)
        {
            MiHoYoInstallation found = MiHoYoLauncherLocator.ResolveInstallation([install], registryRecordFound: true, []);
            Assert.Equal(MiHoYoInstallStatus.Found, found.Status);
            Assert.Equal(install, found.InstallDirectory);
            Assert.Equal(Version, found.Version);
            Assert.Equal(Path.Combine(install, Version, "resources", "feapp.dat"), found.FeappPath);
        }
    }

    [Fact]
    public void NewerUnsupportedDirectory_IsNotReportedAsSupportedOrInjected_WhileOlderSupportedInjectionIsDetected()
    {
        var (temp, patch, install, _) = Setup();
        using (temp)
        {
            string supportedTarget = Path.Combine(install, Version, "resources", "feapp.dat");
            File.WriteAllBytes(supportedTarget, PatchedContent);
            string newerVersion = "1.21.0.0";
            string newerDirectory = Path.Combine(install, newerVersion);
            Directory.CreateDirectory(Path.Combine(newerDirectory, "resources"));
            File.WriteAllText(Path.Combine(newerDirectory, "resources", "feapp.dat"), "new-version-feapp");
            File.WriteAllText(Path.Combine(newerDirectory, "HYP.exe"), "new-host");

            MiHoYoInstallation active = MiHoYoLauncherLocator.ResolveInstallation([install], registryRecordFound: true, []);

            Assert.Equal(newerVersion, active.Version);
            Assert.Equal(Path.Combine(newerDirectory, "resources", "feapp.dat"), active.FeappPath);
            Assert.False(MiHoYoLauncherInstaller.IsInstallationSupported(active));
            Assert.Equal(LauncherInjectionState.Unknown, MiHoYoLauncherInstaller.InspectState(active, patch));
            Assert.Equal(LauncherInjectionState.Current, MiHoYoLauncherInstaller.InspectSupportedDirectoryState(install, patch));
        }
    }

    [Fact]
    public void SupportedActiveDirectory_UsesItsOwnVersionDirectoryForInspection()
    {
        var (temp, patch, install, work) = Setup();
        using (temp)
        {
            CreateEngine(patch, install, work).Run();
            MiHoYoInstallation active = MiHoYoLauncherLocator.ResolveInstallation([install], registryRecordFound: true, []);

            Assert.True(MiHoYoLauncherInstaller.IsInstallationSupported(active));
            Assert.Equal(LauncherInjectionState.Current, MiHoYoLauncherInstaller.InspectState(active, patch));
            Assert.Equal(LauncherInjectionState.Current, MiHoYoLauncherInstaller.InspectSupportedDirectoryState(install, patch));
        }
    }

    [Fact]
    public void Locator_ReportsNotFoundAndIncomplete()
    {
        using var temp = new TempDirectory();
        MiHoYoInstallation none = MiHoYoLauncherLocator.ResolveInstallation([temp.Combine("missing")], registryRecordFound: false, []);
        Assert.Equal(MiHoYoInstallStatus.NotFound, none.Status);

        string incomplete = temp.Combine("miHoYo Launcher");
        Directory.CreateDirectory(incomplete);
        File.WriteAllText(Path.Combine(incomplete, "launcher.exe"), "fake");
        MiHoYoInstallation bad = MiHoYoLauncherLocator.ResolveInstallation([incomplete], registryRecordFound: true, []);
        Assert.Equal(MiHoYoInstallStatus.Incomplete, bad.Status);
    }

    [Fact]
    public void PluginDirectoryAttributes_CanHideAndUnhideSelectedFolder()
    {
        using var temp = new TempDirectory();
        string directory = temp.Combine("Custom", "Plugins");
        Assert.True(PluginDirectoryAttributes.Apply(directory, hidden: true, out string? error), error);
        Assert.True(Directory.Exists(directory));
        Assert.True((File.GetAttributes(directory) & FileAttributes.Hidden) != 0);
        Assert.True(PluginDirectoryAttributes.Apply(directory, hidden: false, out error), error);
        Assert.True((File.GetAttributes(directory) & FileAttributes.Hidden) == 0);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Abyss"), PluginLocation.DefaultRootPath);
        Assert.Equal(PluginLocation.DefaultRootPath, PluginCatalog.DefaultRootPath);
        Assert.Equal(PluginLocation.ResolveConfiguredRootPath(), PluginBundle.DefaultDestinationDirectory);
    }

    [Fact]
    public void PluginsOnlyMode_InstallsBundledPluginsWithoutStarward()
    {
        using var temp = new TempDirectory();
        using var pluginTemp = new TempDirectory();
        TestPayload app = TestData.CreatePayload(temp);
        TestPayload plugins = TestData.CreatePayload(pluginTemp, TestData.PluginFiles);
        string pluginDir = temp.Combine("Documents", "Abyss");
        var engine = new InstallerEngine(new InstallOptions
        {
            PluginsOnly = true,
            Payload = app.OpenPackage(),
            PluginPayload = plugins.OpenPackage(),
            PluginDirectory = pluginDir,
            WorkRoot = temp.Combine("work"),
        });

        InstallResult result = engine.Run();

        Assert.Equal(InstallOutcome.Installed, result.Outcome);
        Assert.Equal(11, result.AddedPluginFiles);
        Assert.Equal(0, result.ChangedFiles);
        Assert.Equal(0, result.AddedFiles);
        Assert.Equal(string.Empty, result.TargetDirectory);
        Assert.Equal(5, result.InstalledPlugins.Count);
        Assert.Equal(InstallOutcome.AlreadyInstalled, engine.Run().Outcome);
    }
}
