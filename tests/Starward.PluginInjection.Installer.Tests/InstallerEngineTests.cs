using Starward.PluginInjection.Installer;

namespace Starward.PluginInjection.Installer.Tests;

public sealed class InstallerEngineTests
{
    [Fact]
    public void FreshInstall_ReplacesOfficialFiles_AddsInjection_AndPreservesUnrelatedFiles()
    {
        using var temp = new TempDirectory();
        TestPayload payload = TestData.CreatePayload(temp);
        string target = TestData.CreateBaselineTarget(temp);
        string workRoot = temp.Combine("work");
        var progress = new RecordingProgress();

        InstallResult result = TestData.CreateEngine(payload, target, workRoot).Run(progress);

        Assert.Equal(InstallOutcome.Installed, result.Outcome);
        Assert.Equal(3, result.ChangedFiles);
        Assert.Equal(2, result.AddedFiles);
        foreach (KeyValuePair<string, byte[]> file in payload.Files)
        {
            Assert.Equal(TestData.Sha256(file.Value), TestData.Sha256File(Path.Combine(target, file.Key)));
        }
        Assert.Equal("official-setup-preserve", File.ReadAllText(Path.Combine(target, "Starward.Setup.exe")));
        Assert.Equal("official-package-preserve", File.ReadAllText(Path.Combine(target, "Starward.Package.msix")));
        Assert.Equal("old-resource-preserve", File.ReadAllText(Path.Combine(target, "zh-CN", "old.resources.dll")));

        Assert.NotNull(result.BackupDirectory);
        Assert.Equal("old-starward-core", File.ReadAllText(Path.Combine(result.BackupDirectory!, "Starward.dll")));
        Assert.Equal("old-starward-exe", File.ReadAllText(Path.Combine(result.BackupDirectory!, "Starward.exe")));
        Assert.False(File.Exists(Path.Combine(result.BackupDirectory!, "Starward.PluginInjection.dll")));
        Assert.True(File.Exists(Path.Combine(result.BackupDirectory!, "installer-backup.json")));
        Assert.NotNull(result.LogPath);
        Assert.True(File.Exists(result.LogPath!));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(workRoot, "staging")));

        Assert.Equal(100, progress.Items[^1].Percent);
        Assert.Equal(InstallStage.Completed, progress.Items[^1].Stage);
        Assert.True(progress.Items.Zip(progress.Items.Skip(1)).All(x => x.First.Percent <= x.Second.Percent));
        Assert.Contains(progress.Items, x => x.Stage == InstallStage.Extracting);
        Assert.Contains(progress.Items, x => x.Stage == InstallStage.BackingUp);
        Assert.Contains(progress.Items, x => x.Stage == InstallStage.Applying);
        Assert.Contains(progress.Items, x => x.Stage == InstallStage.Verifying);
    }

    [Fact]
    public void SecondRun_IsIdempotent_AndDoesNotRewriteFiles()
    {
        using var temp = new TempDirectory();
        TestPayload payload = TestData.CreatePayload(temp);
        string target = TestData.CreateBaselineTarget(temp);
        string workRoot = temp.Combine("work");
        InstallResult first = TestData.CreateEngine(payload, target, workRoot).Run();
        var timestamps = payload.Files.Keys.ToDictionary(x => x, x => File.GetLastWriteTimeUtc(Path.Combine(target, x)));
        int backupsBefore = Directory.GetDirectories(Path.Combine(workRoot, "backups")).Length;
        int logsBefore = Directory.GetFiles(Path.Combine(workRoot, "logs")).Length;

        InstallResult second = TestData.CreateEngine(payload, target, workRoot).Run();

        Assert.Equal(InstallOutcome.AlreadyInstalled, second.Outcome);
        Assert.Equal(0, second.ChangedFiles);
        Assert.Equal(0, second.AddedFiles);
        Assert.Null(second.LogPath);
        Assert.Equal(backupsBefore, Directory.GetDirectories(Path.Combine(workRoot, "backups")).Length);
        Assert.Equal(logsBefore, Directory.GetFiles(Path.Combine(workRoot, "logs")).Length);
        foreach (KeyValuePair<string, DateTime> item in timestamps)
        {
            Assert.Equal(item.Value, File.GetLastWriteTimeUtc(Path.Combine(target, item.Key)));
        }
        Assert.NotNull(first.LogPath);
    }

    [Fact]
    public void Reinstall_RepairsModifiedAndMissingFiles()
    {
        using var temp = new TempDirectory();
        TestPayload payload = TestData.CreatePayload(temp);
        string target = TestData.CreateBaselineTarget(temp);
        string workRoot = temp.Combine("work");
        TestData.CreateEngine(payload, target, workRoot).Run();

        File.WriteAllText(Path.Combine(target, "Starward.PluginInjection.dll"), "corrupted");
        File.Delete(Path.Combine(target, "zh-CN", "Starward.Language.resources.dll"));
        InstallResult repaired = TestData.CreateEngine(payload, target, workRoot).Run();

        Assert.Equal(InstallOutcome.Installed, repaired.Outcome);
        Assert.Equal(1, repaired.ChangedFiles);
        Assert.Equal(1, repaired.AddedFiles);
        Assert.Equal("new-plugin-injection", File.ReadAllText(Path.Combine(target, "Starward.PluginInjection.dll")));
        Assert.Equal("new-chinese-resources", File.ReadAllText(Path.Combine(target, "zh-CN", "Starward.Language.resources.dll")));
        Assert.Equal("corrupted", File.ReadAllText(Path.Combine(repaired.BackupDirectory!, "Starward.PluginInjection.dll")));
        Assert.Equal(InstallOutcome.AlreadyInstalled, TestData.CreateEngine(payload, target, workRoot).Run().Outcome);
    }

    [Fact]
    public void RunningStarward_FailsBeforeChangingAnything()
    {
        using var temp = new TempDirectory();
        TestPayload payload = TestData.CreatePayload(temp);
        string target = TestData.CreateBaselineTarget(temp);
        string workRoot = temp.Combine("work");

        InstallerException ex = Assert.Throws<InstallerException>(() => TestData.CreateEngine(payload, target, workRoot, () => true).Run());

        Assert.Equal(InstallFailureKind.StarwardRunning, ex.Kind);
        Assert.True(ex.RolledBack);
        Assert.Null(ex.LogPath);
        Assert.False(Directory.Exists(workRoot));
        Assert.Equal("old-starward-core", File.ReadAllText(Path.Combine(target, "Starward.dll")));
        Assert.False(File.Exists(Path.Combine(target, "Starward.PluginInjection.dll")));
    }

    [Fact]
    public void FailureWhileApplying_RollsBackEveryAlreadyAppliedFile()
    {
        using var temp = new TempDirectory();
        var files = new Dictionary<string, byte[]>
        {
            ["A.dll"] = "new-a"u8.ToArray(),
            ["Z.dll"] = "new-z"u8.ToArray(),
        };
        TestPayload payload = TestData.CreatePayload(temp, files);
        string target = temp.Combine("ProgramFiles", "Starward");
        Directory.CreateDirectory(Path.Combine(target, "Z.dll"));
        File.WriteAllText(Path.Combine(target, "Starward.exe"), "official-host-preserve");
        File.WriteAllText(Path.Combine(target, "A.dll"), "old-a");
        File.WriteAllText(Path.Combine(target, "Z.dll", "keep.txt"), "existing-directory");
        string workRoot = temp.Combine("work");

        InstallerException ex = Assert.Throws<InstallerException>(() => TestData.CreateEngine(payload, target, workRoot).Run());

        Assert.True(ex.RolledBack);
        Assert.True(ex.Kind is InstallFailureKind.CopyFailed or InstallFailureKind.AccessDenied, $"unexpected kind {ex.Kind}: {ex.Message}");
        Assert.Equal("old-a", File.ReadAllText(Path.Combine(target, "A.dll")));
        Assert.Equal("official-host-preserve", File.ReadAllText(Path.Combine(target, "Starward.exe")));
        Assert.Equal("existing-directory", File.ReadAllText(Path.Combine(target, "Z.dll", "keep.txt")));
        Assert.DoesNotContain(Directory.GetFiles(target, "*.tmp", SearchOption.AllDirectories), x => x.Contains("starward-installer", StringComparison.Ordinal));
        Assert.NotNull(ex.BackupDirectory);
        Assert.Equal("old-a", File.ReadAllText(Path.Combine(ex.BackupDirectory!, "A.dll")));
        Assert.NotNull(ex.LogPath);
        Assert.True(File.Exists(ex.LogPath));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(workRoot, "staging")));
    }

    [Fact]
    public void CorruptedArchive_FailsPayloadValidation_BeforeTargetIsTouched()
    {
        using var temp = new TempDirectory();
        TestPayload payload = TestData.CreatePayload(temp, corruptFirstEntry: "Starward.exe");
        string target = TestData.CreateBaselineTarget(temp);
        string workRoot = temp.Combine("work");

        InstallerException ex = Assert.Throws<InstallerException>(() => TestData.CreateEngine(payload, target, workRoot).Run());

        Assert.Equal(InstallFailureKind.PayloadInvalid, ex.Kind);
        Assert.True(ex.RolledBack);
        Assert.Equal("old-starward-exe", File.ReadAllText(Path.Combine(target, "Starward.exe")));
        Assert.Equal("old-starward-core", File.ReadAllText(Path.Combine(target, "Starward.dll")));
        Assert.False(File.Exists(Path.Combine(target, "Starward.PluginInjection.dll")));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(workRoot, "staging")));
        Assert.False(Directory.Exists(Path.Combine(workRoot, "backups")));
    }

    [Fact]
    public void UnexpectedArchiveEntry_IsRejected()
    {
        using var temp = new TempDirectory();
        TestPayload payload = TestData.CreatePayload(temp, extraEntries: new Dictionary<string, byte[]> { ["unexpected.dll"] = "extra"u8.ToArray() });
        string target = TestData.CreateBaselineTarget(temp);

        InstallerException ex = Assert.Throws<InstallerException>(() => TestData.CreateEngine(payload, target, temp.Combine("work")).Run());

        Assert.Equal(InstallFailureKind.PayloadInvalid, ex.Kind);
        Assert.Equal("old-starward-core", File.ReadAllText(Path.Combine(target, "Starward.dll")));
    }

    [Fact]
    public void MissingStarwardExecutable_IsReportedAsIncomplete()
    {
        using var temp = new TempDirectory();
        TestPayload payload = TestData.CreatePayload(temp);
        string target = temp.Combine("empty-target");
        Directory.CreateDirectory(target);

        InstallerException ex = Assert.Throws<InstallerException>(() => TestData.CreateEngine(payload, target, temp.Combine("work")).Run());

        Assert.Equal(InstallFailureKind.IncompleteInstallation, ex.Kind);
        Assert.Empty(Directory.GetFileSystemEntries(target));
    }
}
