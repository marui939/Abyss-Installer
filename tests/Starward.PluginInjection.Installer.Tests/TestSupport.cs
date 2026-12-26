using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Starward.PluginInjection.Installer;

namespace Starward.PluginInjection.Installer.Tests;

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "starward-installer-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch (Exception)
        {
        }
    }
}

internal sealed class RecordingProgress : IProgress<InstallProgress>
{
    public List<InstallProgress> Items { get; } = [];

    public void Report(InstallProgress value) => Items.Add(value);
}

internal sealed class TestPayload
{
    public required TempDirectory Temp { get; init; }

    public required string ZipPath { get; init; }

    public required string ManifestPath { get; init; }

    public required Dictionary<string, byte[]> Files { get; init; }

    public required string Version { get; init; }

    public PayloadPackage OpenPackage() => PayloadPackage.FromFiles(ManifestPath, () => File.OpenRead(ZipPath));
}

internal static class TestData
{
    public static readonly Dictionary<string, byte[]> PayloadFiles = new()
    {
        ["Starward.exe"] = Encoding.UTF8.GetBytes("new-starward-exe"),
        ["Starward.dll"] = Encoding.UTF8.GetBytes("new-starward-core"),
        ["Starward.runtimeconfig.json"] = Encoding.UTF8.GetBytes("{\"runtime\":\"new\"}"),
        ["Starward.PluginInjection.dll"] = Encoding.UTF8.GetBytes("new-plugin-injection"),
        ["zh-CN\\Starward.Language.resources.dll"] = Encoding.UTF8.GetBytes("new-chinese-resources"),
    };

    public static readonly Dictionary<string, byte[]> PluginFiles = new()
    {
        ["FuFuPlugin/config.ini"] = Encoding.UTF8.GetBytes("[General]\nName = FufuLauncher-Plugin\nFile = FufuLauncher.UnlockerIsland.dll\n"),
        ["FuFuPlugin/FufuLauncher.UnlockerIsland.dll"] = Encoding.UTF8.GetBytes("bundled-main-plugin-dll"),
        ["Autopickup/config.ini"] = Encoding.UTF8.GetBytes("[General]\nName = 自动拾取\nFile = Autopickup.dll\n"),
        ["Autopickup/Autopickup.dll"] = Encoding.UTF8.GetBytes("bundled-autopickup-dll"),
        ["Drop/config.ini"] = Encoding.UTF8.GetBytes("[General]\nName = Drop-Plugin\nFile = Drop.dll\n"),
        ["Drop/Drop.dll.disabled"] = Encoding.UTF8.GetBytes("bundled-drop-disabled"),
        ["Drop/README.md"] = Encoding.UTF8.GetBytes("bundled-drop-readme"),
        ["FPS/config.ini"] = Encoding.UTF8.GetBytes("[General]\nName = 帧数显示\nFile = FPS.dll\n"),
        ["FPS/FPS.disabled"] = Encoding.UTF8.GetBytes("bundled-fps-disabled"),
        ["SkillCdDisplayPlugin/config.ini"] = Encoding.UTF8.GetBytes("[General]\nName = 显示全队技能CD\nFile = DisplayCD.dll\n"),
        ["SkillCdDisplayPlugin/DisplayCD.dll"] = Encoding.UTF8.GetBytes("bundled-skill-cd-dll"),
    };

    public static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static string Sha256File(string path) => PayloadInspector.ComputeSha256(path);

    public static TestPayload CreatePayload(
        TempDirectory temp,
        Dictionary<string, byte[]>? files = null,
        string version = "0.19.6",
        string? corruptFirstEntry = null,
        IReadOnlyDictionary<string, byte[]>? extraEntries = null)
    {
        files ??= PayloadFiles;
        string zipPath = temp.Combine("payload.zip");
        using (var stream = File.Create(zipPath))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            bool first = true;
            foreach (KeyValuePair<string, byte[]> file in files)
            {
                ZipArchiveEntry entry = archive.CreateEntry(file.Key, CompressionLevel.Optimal);
                using Stream entryStream = entry.Open();
                byte[] data = file.Value;
                if (first && corruptFirstEntry is not null)
                {
                    byte[] corrupted = (byte[])data.Clone();
                    corrupted[0] ^= 0xFF;
                    entryStream.Write(corrupted);
                }
                else
                {
                    entryStream.Write(data);
                }
                first = false;
            }
            if (extraEntries is not null)
            {
                foreach (KeyValuePair<string, byte[]> file in extraEntries)
                {
                    ZipArchiveEntry entry = archive.CreateEntry(file.Key, CompressionLevel.Optimal);
                    using Stream entryStream = entry.Open();
                    entryStream.Write(file.Value);
                }
            }
        }
        string manifestPath = temp.Combine("manifest.json");
        var manifest = new
        {
            schemaVersion = 1,
            productVersion = version,
            fileCount = files.Count,
            files = files.Select(x => new { path = x.Key, length = x.Value.Length, sha256 = Sha256(x.Value) }).ToArray(),
        };
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), new UTF8Encoding(false));
        return new TestPayload { Temp = temp, ZipPath = zipPath, ManifestPath = manifestPath, Files = files, Version = version };
    }

    public static string CreateBaselineTarget(TempDirectory temp)
    {
        string target = temp.Combine("ProgramFiles", "Starward");
        Directory.CreateDirectory(System.IO.Path.Combine(target, "zh-CN"));
        File.WriteAllText(System.IO.Path.Combine(target, "Starward.exe"), "old-starward-exe");
        File.WriteAllText(System.IO.Path.Combine(target, "Starward.dll"), "old-starward-core");
        File.WriteAllText(System.IO.Path.Combine(target, "Starward.runtimeconfig.json"), "{\"runtime\":\"old\"}");
        File.WriteAllText(System.IO.Path.Combine(target, "Starward.Setup.exe"), "official-setup-preserve");
        File.WriteAllText(System.IO.Path.Combine(target, "Starward.Package.msix"), "official-package-preserve");
        File.WriteAllText(System.IO.Path.Combine(target, "StarwardInstallFolder"), target);
        File.WriteAllText(System.IO.Path.Combine(target, "zh-CN", "old.resources.dll"), "old-resource-preserve");
        return target;
    }

    public static InstallerEngine CreateEngine(TestPayload payload, string target, string workRoot, Func<bool>? running = null, bool allowVersionChange = false, TestPayload? plugins = null, string? pluginDirectory = null)
    {
        return new InstallerEngine(new InstallOptions
        {
            TargetDirectory = target,
            Payload = payload.OpenPackage(),
            WorkRoot = workRoot,
            IsStarwardRunning = running ?? (() => false),
            AllowVersionChange = allowVersionChange,
            PluginPayload = plugins?.OpenPackage(),
            PluginDirectory = pluginDirectory,
        });
    }

    public static string? FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(System.IO.Path.Combine(directory.FullName, "Starward.slnx")))
            {
                return directory.FullName;
            }
            directory = directory.Parent;
        }
        return null;
    }
}
