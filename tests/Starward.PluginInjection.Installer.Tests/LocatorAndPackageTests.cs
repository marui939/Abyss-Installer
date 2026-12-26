using System.Text.Json;
using Starward.PluginInjection.Installer;

namespace Starward.PluginInjection.Installer.Tests;

public sealed class LocatorAndPackageTests
{
    [Fact]
    public void LocateResolution_ReportsNotFound_WhenNothingIsInstalled()
    {
        using var temp = new TempDirectory();
        string empty = temp.Combine("empty");
        Directory.CreateDirectory(empty);

        StarwardInstallation result = StarwardLocator.ResolveInstallation([], registryRecordFound: false, [empty]);

        Assert.Equal(StarwardInstallStatus.NotFound, result.Status);
        Assert.Null(result.InstallDirectory);
    }

    [Fact]
    public void LocateResolution_ReportsIncomplete_WhenRegistryRecordHasNoExecutable()
    {
        using var temp = new TempDirectory();
        string stale = temp.Combine("stale-install");

        StarwardInstallation result = StarwardLocator.ResolveInstallation([stale], registryRecordFound: true, []);

        Assert.Equal(StarwardInstallStatus.Incomplete, result.Status);
        Assert.Equal(stale, result.InstallDirectory);
    }

    [Fact]
    public void LocateResolution_PrefersRegisteredInstall_OverFallback()
    {
        using var temp = new TempDirectory();
        string registered = temp.Combine("registered");
        string fallback = temp.Combine("fallback");
        Directory.CreateDirectory(registered);
        Directory.CreateDirectory(fallback);
        File.WriteAllText(Path.Combine(registered, "Starward.exe"), "registered");
        File.WriteAllText(Path.Combine(fallback, "Starward.exe"), "fallback");

        StarwardInstallation result = StarwardLocator.ResolveInstallation([registered], registryRecordFound: true, [fallback]);

        Assert.Equal(StarwardInstallStatus.Found, result.Status);
        Assert.Equal(registered, result.InstallDirectory);
    }

    [Fact]
    public void LocateResolution_UsesDefaultDirectory_WhenRegistryLocationIsStale()
    {
        using var temp = new TempDirectory();
        string fallback = temp.Combine("default-Starward");
        Directory.CreateDirectory(fallback);
        File.WriteAllText(Path.Combine(fallback, "Starward.exe"), "fallback");

        StarwardInstallation result = StarwardLocator.ResolveInstallation([temp.Combine("missing")], registryRecordFound: true, [fallback]);

        Assert.Equal(StarwardInstallStatus.Found, result.Status);
        Assert.Equal(fallback, result.InstallDirectory);
    }

    [Theory]
    [InlineData("0.19.6", "0.19.6", true)]
    [InlineData("0.19.6.0", "0.19.6", true)]
    [InlineData("0.19.6+7970990", "0.19.6", true)]
    [InlineData("0.19.7", "0.19.6", false)]
    [InlineData(null, "0.19.6", true)]
    public void VersionComparison_HandlesEquivalentAndDifferentVersions(string? installed, string expected, bool matches)
    {
        Assert.Equal(matches, StarwardVersion.Matches(installed, expected));
    }

    [Theory]
    [InlineData("../outside.dll")]
    [InlineData("folder/../../outside.dll")]
    [InlineData("/absolute.dll")]
    [InlineData("C:\\absolute.dll")]
    [InlineData("folder\\..\\outside.dll")]
    [InlineData("folder//empty.dll")]
    [InlineData("CON")]
    [InlineData("folder/file.dll.")]
    public void Manifest_RejectsUnsafeRelativePaths(string path)
    {
        string json = BuildManifestJson([(path, 1, new string('a', 64))]);

        Assert.Throws<InvalidDataException>(() => PayloadPackage.ParseManifest(json));
    }

    [Fact]
    public void Manifest_RejectsDuplicatePathsIgnoringCase()
    {
        string json = BuildManifestJson([("Starward.dll", 1, new string('a', 64)), ("starward.dll", 1, new string('b', 64))]);

        Assert.Throws<InvalidDataException>(() => PayloadPackage.ParseManifest(json));
    }

    [Fact]
    public void Manifest_RejectsInvalidHashAndCountMismatch()
    {
        string badHash = BuildManifestJson([("Starward.dll", 1, "not-a-hash")]);
        string badCount = BuildManifestJson([("Starward.dll", 1, new string('a', 64))], fileCount: 2);

        Assert.Throws<InvalidDataException>(() => PayloadPackage.ParseManifest(badHash));
        Assert.Throws<InvalidDataException>(() => PayloadPackage.ParseManifest(badCount));
    }

    [Fact]
    public void Manifest_AcceptsValidCamelCaseJson()
    {
        string json = BuildManifestJson([("zh-CN/Starward.Language.resources.dll", 12, new string('A', 64))]);

        PayloadManifest manifest = PayloadPackage.ParseManifest(json);

        Assert.Equal("0.19.6", manifest.ProductVersion);
        Assert.Equal("zh-CN/Starward.Language.resources.dll", manifest.Files[0].Path);
        Assert.Equal(new string('a', 64), manifest.Files[0].Sha256);
    }

    private static string BuildManifestJson((string Path, long Length, string Sha256)[] files, int? fileCount = null)
    {
        var manifest = new
        {
            schemaVersion = 1,
            productVersion = "0.19.6",
            fileCount = fileCount ?? files.Length,
            files = files.Select(x => new { path = x.Path, length = x.Length, sha256 = x.Sha256 }).ToArray(),
        };
        return JsonSerializer.Serialize(manifest);
    }
}
