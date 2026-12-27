using Starward.PluginInjection.Installer;

namespace Starward.PluginInjection.Installer.Tests;

public sealed class SelfUpdateTests
{
    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData("v1.2.0", 1, 2, 0, 0)]
    [InlineData("1.2.0-beta.1", 1, 2, 0, 0)]
    [InlineData("V2.0.0.3", 2, 0, 0, 3)]
    [InlineData("1.10.2", 1, 10, 2, 0)]
    public void Version_parser_accepts_release_tags(string text, int a, int b, int c, int d)
    {
        Assert.Equal(new Version(a, b, c, d), SelfUpdateService.ParseVersion(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("1")]
    [InlineData("v1.2.beta")]
    [InlineData("1.2.0-")]
    [InlineData("1.2.0-01")]
    public void Version_parser_rejects_non_versions(string text)
    {
        Assert.Null(SelfUpdateService.ParseVersion(text));
    }

    [Theory]
    [InlineData("1.2.0-beta.1", "1.2.0-beta.2")]
    [InlineData("1.2.0-beta.2", "1.2.0-rc.1")]
    [InlineData("1.2.0-rc.1", "1.2.0")]
    [InlineData("1.2.0", "1.2.1")]
    public void Semantic_versions_sort_prerelease_before_stable(string lower, string higher)
    {
        SelfUpdateVersion a = SelfUpdateService.ParseSemanticVersion(lower)!;
        SelfUpdateVersion b = SelfUpdateService.ParseSemanticVersion(higher)!;
        Assert.True(a.CompareTo(b) < 0);
        Assert.True(b.CompareTo(a) > 0);
    }

    [Fact]
    public void Stable_channel_skips_prerelease_and_selects_highest_stable_release()
    {
        string json = Feed(
            Release("v1.3.0", true, false, "Abyss-Installer-1.3.0-win-x64.exe"),
            Release("v1.2.2-rc.1", false, false, "Abyss-Installer-1.2.2-rc.1-win-x64.exe"),
            Release("v1.2.1", true, false, "Abyss-Installer-1.2.1-win-x64.exe"),
            Release("v1.2.0", false, true, "Abyss-Installer-1.2.0-win-x64.exe"),
            Release("v1.1.8", false, false, "Abyss-Installer-1.1.8-win-x64.exe"));
        UpdateRelease? release = SelfUpdateService.ParseLatestRelease(json, new Version(1, 1, 7, 0));
        Assert.NotNull(release);
        Assert.Equal(new Version(1, 1, 8, 0), release!.Version);
        Assert.Equal("1.1.8", release.VersionText);
        Assert.False(release.IsPrerelease);
        Assert.Equal("新版 1.1.8", release.Title);
        Assert.Equal("修复内容", release.Notes);
        Assert.Equal("https://github.com/marui939/Abyss-Installer/releases/tag/v1.1.8", release.ReleaseUrl);
        Assert.Equal("Abyss-Installer-1.1.8-win-x64.exe", release.AssetName);
        Assert.Equal(18000000, release.AssetSize);
        Assert.Equal(Digest, release.Sha256);
    }

    [Fact]
    public void Preview_channel_selects_higher_prerelease_and_keeps_full_version_suffix()
    {
        string json = Feed(
            Release("v1.3.0", true, true, "Abyss-Installer-1.3.0-win-x64.exe"),
            Release("v1.2.1-rc.1", false, false, "Abyss-Installer-1.2.1-rc.1-win-x64.exe"),
            Release("v1.2.1-beta.2", true, false, "Abyss-Installer-1.2.1-beta.2-win-x64.exe"),
            Release("v1.2.0", false, false, "Abyss-Installer-1.2.0-win-x64.exe"));
        UpdateRelease? release = SelfUpdateService.ParseLatestRelease(json, new Version(1, 2, 0, 0), SelfUpdateChannel.Preview);
        Assert.NotNull(release);
        Assert.Equal("1.2.1-rc.1", release!.VersionText);
        Assert.Equal("v1.2.1-rc.1", release.TagName);
        Assert.True(release.IsPrerelease);
    }

    [Fact]
    public void Prerelease_current_can_upgrade_to_same_version_final_in_preview()
    {
        string json = Feed(Release("v1.3.0", false, false, "Abyss-Installer-1.3.0-win-x64.exe"));
        SelfUpdateVersion current = SelfUpdateService.ParseSemanticVersion("1.3.0-beta.1")!;
        UpdateRelease? release = SelfUpdateService.ParseLatestRelease(json, current, SelfUpdateChannel.Preview);
        Assert.NotNull(release);
        Assert.Equal("1.3.0", release!.VersionText);
        Assert.False(release.IsPrerelease);
    }

    [Fact]
    public void Resolved_installed_version_preserves_informational_prerelease_suffix()
    {
        SelfUpdateVersion current = SelfUpdateService.ResolveCurrentVersion("1.3.0-beta.1+localbuild", new Version(1, 3, 0, 0));
        Assert.Equal("1.3.0-beta.1", current.ToNormalizedString());
        string json = Feed(Release("v1.3.0", false, false, "Abyss-Installer-1.3.0-win-x64.exe"));
        UpdateRelease? final = SelfUpdateService.ParseLatestRelease(json, current, SelfUpdateChannel.Preview);
        Assert.NotNull(final);
        Assert.Equal("1.3.0", final!.VersionText);
        Assert.Equal("1.3.0", SelfUpdateService.ResolveCurrentVersion("not-a-version", new Version(1, 3, 0, 0)).ToNormalizedString());
        SelfUpdateVersion dirtyBuild = SelfUpdateService.ResolveCurrentVersion("1.2.3+1305f6ba2840-dirty", new Version(1, 2, 3, 0));
        Assert.Equal("1.2.3", dirtyBuild.ToNormalizedString());
        Assert.Equal("1305f6ba2840-dirty", dirtyBuild.BuildMetadata);
    }

    [Fact]
    public void Canonical_abyss_exe_asset_is_preferred_over_legacy_name()
    {
        const string json = """
        [{"tag_name":"v1.2.2","name":"深渊安装器 1.2.2","draft":false,"prerelease":false,"body":"修复内容","html_url":"https://github.com/marui939/Abyss-Installer/releases/tag/v1.2.2","assets":[
          {"name":"Abyss-Installer-1.2.2-win-x64.exe","size":18000000,"digest":"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","browser_download_url":"https://github.com/marui939/Abyss-Installer/releases/download/v1.2.2/Abyss-Installer-1.2.2-win-x64.exe"},
          {"name":"Abyss.zip","size":17000000,"digest":"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","browser_download_url":"https://github.com/marui939/Abyss-Installer/releases/download/v1.2.2/Abyss.zip"},
          {"name":"Abyss.exe","size":18000000,"digest":"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","browser_download_url":"https://github.com/marui939/Abyss-Installer/releases/download/v1.2.2/Abyss.exe"}
        ]}]
        """;
        UpdateRelease? release = SelfUpdateService.ParseLatestRelease(json, new Version(1, 2, 1, 0));
        Assert.NotNull(release);
        Assert.Equal("Abyss.exe", release!.AssetName);
        Assert.Equal("https://github.com/marui939/Abyss-Installer/releases/download/v1.2.2/Abyss.exe", release.DownloadUrl.AbsoluteUri);
    }

    [Fact]
    public void Canonical_abyss_exe_is_selected_when_it_is_the_only_executable_asset()
    {
        const string json = """
        [{"tag_name":"v1.2.2","name":"深渊安装器 1.2.2","draft":false,"prerelease":false,"body":"","html_url":"https://github.com/marui939/Abyss-Installer/releases/tag/v1.2.2","assets":[
          {"name":"Abyss.zip","size":17000000,"digest":"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","browser_download_url":"https://github.com/marui939/Abyss-Installer/releases/download/v1.2.2/Abyss.zip"},
          {"name":"Abyss.exe","size":18000000,"digest":"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","browser_download_url":"https://github.com/marui939/Abyss-Installer/releases/download/v1.2.2/Abyss.exe"}
        ]}]
        """;
        UpdateRelease? release = SelfUpdateService.ParseLatestRelease(json, new Version(1, 2, 1, 0));
        Assert.NotNull(release);
        Assert.Equal("Abyss.exe", release!.AssetName);
        Assert.Equal("https://github.com/marui939/Abyss-Installer/releases/download/v1.2.2/Abyss.exe", release.DownloadUrl.AbsoluteUri);
    }

    [Fact]
    public void Release_contract_prefers_the_canonical_asset_and_keeps_legacy_alias_compatibility()
    {
        Assert.Equal("Abyss.exe", SelfUpdateService.UpdateAssetName);
        Assert.Equal(0, SelfUpdateService.GetUpdateAssetPriority("Abyss.exe"));
        Assert.Equal(0, SelfUpdateService.GetUpdateAssetPriority("abyss.EXE"));
        Assert.Equal(1, SelfUpdateService.GetUpdateAssetPriority("Abyss-Installer-1.2.3-win-x64.exe"));
        Assert.Equal(-1, SelfUpdateService.GetUpdateAssetPriority("Abyss.zip"));
        Assert.Equal(-1, SelfUpdateService.GetUpdateAssetPriority("Abyss.exe.sha256"));
    }

    [Fact]
    public void Invalid_canonical_asset_does_not_hide_a_valid_legacy_alias()
    {
        const string json = """
        [{"tag_name":"v1.2.3","name":"深渊安装器 1.2.3","draft":false,"prerelease":false,"body":"","html_url":"https://github.com/marui939/Abyss-Installer/releases/tag/v1.2.3","assets":[
          {"name":"Abyss.exe","size":18000000,"digest":"sha256:not-a-valid-digest","browser_download_url":"https://github.com/marui939/Abyss-Installer/releases/download/v1.2.3/Abyss.exe"},
          {"name":"Abyss-Installer-1.2.3-win-x64.exe","size":18000000,"digest":"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","browser_download_url":"https://github.com/marui939/Abyss-Installer/releases/download/v1.2.3/Abyss-Installer-1.2.3-win-x64.exe"}
        ]}]
        """;
        UpdateRelease? release = SelfUpdateService.ParseLatestRelease(json, new Version(1, 2, 2, 0));
        Assert.NotNull(release);
        Assert.Equal("Abyss-Installer-1.2.3-win-x64.exe", release!.AssetName);
        Assert.Equal("https://github.com/marui939/Abyss-Installer/releases/download/v1.2.3/Abyss-Installer-1.2.3-win-x64.exe", release.DownloadUrl.AbsoluteUri);
        Assert.Equal(18_000_000, release.AssetSize);
        Assert.Equal(Digest, release.Sha256);
    }

    [Fact]
    public void Release_without_asset_digest_is_not_used_for_automatic_update()
    {
        const string json = """
        [{"tag_name":"v9.0.0","name":"no digest","draft":false,"assets":[{"name":"Abyss-Installer-9.0.0-win-x64.exe","size":18000000,"browser_download_url":"https://github.com/marui939/Abyss-Installer/releases/download/v9.0.0/Abyss-Installer-9.0.0-win-x64.exe"}]}]
        """;
        Assert.Null(SelfUpdateService.ParseLatestRelease(json, new Version(1, 0, 0, 0)));
    }

    [Fact]
    public void Primary_release_feed_is_official_github_api()
    {
        string feed = Assert.Single(SelfUpdateService.ReleaseFeedUrls);
        var uri = new Uri(feed);
        Assert.Equal(Uri.UriSchemeHttps, uri.Scheme);
        Assert.Equal("api.github.com", uri.Host);
        Assert.Equal("/repos/marui939/Abyss-Installer/releases", uri.AbsolutePath);
    }

    [Fact]
    public void Mirror_urls_wrap_the_official_release_asset()
    {
        var release = new UpdateRelease(new Version(9, 1, 0, 0), "9.1.0", "v9.1.0", "test", "", SelfUpdateService.ReleasesPage, "Abyss-Installer-9.1.0-win-x64.exe", new Uri("https://github.com/marui939/Abyss-Installer/releases/download/v9.1.0/Abyss-Installer-9.1.0-win-x64.exe"), 123456, Digest);
        foreach (MirrorEndpoint mirror in SelfUpdateService.Mirrors)
        {
            Uri actual = SelfUpdateService.GetMirrorUrl(mirror, release);
            Assert.Equal(string.IsNullOrEmpty(mirror.Prefix) ? release.DownloadUrl : new Uri(mirror.Prefix + release.DownloadUrl.AbsoluteUri), actual);
        }
        Assert.True(SelfUpdateService.Mirrors.Count(x => !string.IsNullOrEmpty(x.Prefix)) >= 5);
    }

    private static string Release(string tag, bool draft, bool prerelease, string assetName)
    {
        string version = tag.TrimStart('v');
        return $$"""{"tag_name":"{{tag}}","name":"新版 {{version}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(prerelease ? "true" : "false")}},"body":"修复内容","html_url":"https://github.com/marui939/Abyss-Installer/releases/tag/{{tag}}","assets":[{"name":"SHA256SUMS.txt","size":200,"digest":"sha256:{{Digest}}","browser_download_url":"https://github.com/x/sums.txt"},{"name":"{{assetName}}","size":18000000,"digest":"sha256:{{Digest}}","browser_download_url":"https://github.com/marui939/Abyss-Installer/releases/download/{{tag}}/{{assetName}}"}]}""";
    }

    private static string Feed(params string[] releases) => "[" + string.Join(",", releases) + "]";
}
