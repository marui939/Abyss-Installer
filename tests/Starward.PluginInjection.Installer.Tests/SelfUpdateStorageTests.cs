namespace Starward.PluginInjection.Installer.Tests;

public sealed class SelfUpdateStorageTests
{
    [Fact]
    public void Strict_directory_validation_accepts_only_direct_guid_child()
    {
        using var temp = new TempDirectory();
        var storage = new SelfUpdateStorage(temp.Combine("AbyssInstallerUpdate"));
        string valid = storage.CreateUpdateDirectory();
        Assert.True(storage.IsUpdateDirectory(valid));
        Assert.True(storage.IsStrictUpdateFile(Path.Combine(valid, "asset.exe")));
        Assert.False(storage.IsUpdateDirectory(storage.BaseRoot));
        Assert.False(storage.IsUpdateDirectory(Path.Combine(valid, "nested")));
        string invalid = Path.Combine(storage.BaseRoot, "not-a-guid");
        Directory.CreateDirectory(invalid);
        Assert.False(storage.IsUpdateDirectory(invalid));
        Assert.False(storage.TryDeleteUpdateDirectory(invalid));
        Assert.True(Directory.Exists(invalid));
    }

    [Fact]
    public void Strict_delete_removes_directory_containing_spaces_and_cmd_metacharacters_without_touching_siblings()
    {
        using var temp = new TempDirectory();
        string baseRoot = temp.Combine("AbyssInstallerUpdate space & %TEMP% ! (x) 中文");
        var storage = new SelfUpdateStorage(baseRoot);
        string target = storage.CreateUpdateDirectory();
        File.WriteAllText(Path.Combine(target, "asset.exe"), "payload & calc.exe");
        string sibling = temp.Combine("AbyssInstallerUpdate", Path.GetFileName(target));
        Directory.CreateDirectory(sibling);
        File.WriteAllText(Path.Combine(sibling, "keep.txt"), "keep");
        Assert.True(storage.TryDeleteUpdateDirectory(target));
        Assert.False(Directory.Exists(target));
        Assert.True(File.Exists(Path.Combine(sibling, "keep.txt")));
        Assert.False(storage.TryDeleteUpdateDirectory(sibling));
    }

    [Fact]
    public void Stale_cleanup_removes_only_old_valid_guid_directories()
    {
        using var temp = new TempDirectory();
        var storage = new SelfUpdateStorage(temp.Combine("AbyssInstallerUpdate"));
        string old = storage.CreateUpdateDirectory();
        string fresh = storage.CreateUpdateDirectory();
        string invalid = Path.Combine(storage.BaseRoot, "keep-me");
        File.WriteAllText(Path.Combine(old, "old.exe"), "old");
        File.WriteAllText(Path.Combine(fresh, "fresh.exe"), "fresh");
        Directory.CreateDirectory(invalid);
        File.WriteAllText(Path.Combine(invalid, "keep.txt"), "keep");
        DateTime oldTime = DateTime.UtcNow.AddDays(-2);
        Directory.SetLastWriteTimeUtc(old, oldTime);
        Directory.SetLastWriteTimeUtc(invalid, oldTime);
        int deleted = storage.CleanupStaleDirectories(TimeSpan.FromHours(24));
        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(fresh));
        Assert.True(Directory.Exists(invalid));
    }

    [Fact]
    public void Readiness_signal_accepts_only_strict_update_file_and_guid_token()
    {
        using var temp = new TempDirectory();
        var storage = new SelfUpdateStorage(temp.Combine("AbyssInstallerUpdate"));
        string updateDirectory = storage.CreateUpdateDirectory();
        string token = Guid.NewGuid().ToString("N");
        string ready = Path.Combine(updateDirectory, ".ready-" + token);
        Assert.True(SelfUpdateReadiness.TrySignal(["--updated", "--update-ready", token, "--update-ready-file", ready], storage));
        Assert.Equal(token, File.ReadAllText(ready));
        Assert.True(SelfUpdateReadiness.IsHandoff(["--updated", "--update-ready", token, "--update-ready-file", ready], storage));
        string outside = temp.Combine("outside.txt");
        Assert.False(SelfUpdateReadiness.IsHandoff(["--updated", "--update-ready", token, "--update-ready-file", outside], storage));
        Assert.False(SelfUpdateReadiness.IsHandoff(["--updated", "--skip-update-check"], storage));
        Assert.False(SelfUpdateReadiness.TrySignal(["--update-ready", token, "--update-ready-file", outside], storage));
        Assert.False(File.Exists(outside));
        Assert.False(SelfUpdateReadiness.TrySignal(["--update-ready", "not-a-guid", "--update-ready-file", Path.Combine(updateDirectory, "other")], storage));
    }

    [Fact]
    public void Readiness_handoff_uses_inherited_updater_root_when_elevation_changes_temp()
    {
        using var temp = new TempDirectory();
        var storage = new SelfUpdateStorage(temp.Combine("AbyssInstallerUpdate"));
        string updateDirectory = storage.CreateUpdateDirectory();
        string token = Guid.NewGuid().ToString("N");
        string ready = Path.Combine(updateDirectory, ".ready-" + token);
        string[] args = ["--updated", "--update-ready", token, "--update-ready-file", ready];
        string? previous = Environment.GetEnvironmentVariable(SelfUpdateReadiness.RootEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(SelfUpdateReadiness.RootEnvironmentVariable, storage.BaseRoot);
            Assert.True(SelfUpdateReadiness.IsHandoff(args));
            Assert.True(SelfUpdateReadiness.TrySignal(args));
            Assert.Equal(token, File.ReadAllText(ready));
            Environment.SetEnvironmentVariable(SelfUpdateReadiness.RootEnvironmentVariable, temp.Combine("not-the-update-root"));
            Assert.False(SelfUpdateReadiness.IsHandoff(args));
        }
        finally
        {
            Environment.SetEnvironmentVariable(SelfUpdateReadiness.RootEnvironmentVariable, previous);
        }
    }
}
