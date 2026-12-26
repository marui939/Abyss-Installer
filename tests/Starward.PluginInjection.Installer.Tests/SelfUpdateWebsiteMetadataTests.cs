using Starward.PluginInjection.Installer;

namespace Starward.PluginInjection.Installer.Tests;

public sealed class SelfUpdateWebsiteMetadataTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public void Atom_parser_accepts_only_official_release_tag_links()
    {
        const string xml = """
        <feed xmlns="http://www.w3.org/2005/Atom">
          <entry><title>官方版本</title><link rel="alternate" href="https://github.com/marui939/Abyss-Installer/releases/tag/v1.2.3"/><content type="html">&lt;p&gt;说明&lt;/p&gt;</content></entry>
          <entry><title>伪造主机</title><link rel="alternate" href="https://evil.example/marui939/Abyss-Installer/releases/tag/v9.0.0"/><content type="html"/></entry>
          <entry><title>非法版本</title><link rel="alternate" href="https://github.com/marui939/Abyss-Installer/releases/tag/latest"/><content type="html"/></entry>
        </feed>
        """;
        WebsiteReleaseEntry entry = Assert.Single(SelfUpdateWebsiteMetadata.ParseAtom(xml));
        Assert.Equal("v1.2.3", entry.TagName);
        Assert.Equal("官方版本", entry.Title);
        Assert.Equal("说明", entry.Notes);
        Assert.Equal("https://github.com/marui939/Abyss-Installer/releases/tag/v1.2.3", entry.ReleaseUrl.AbsoluteUri);
    }

    [Fact]
    public void Expanded_assets_parser_requires_official_href_and_sha256()
    {
        const string html = """
        <ul>
          <li class="Box-row" data-view-component="true"><a href="https://evil.example/Abyss-Installer.exe">Abyss-Installer-9.0.0-win-x64.exe</a><span>sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef</span></li>
          <li class="Box-row" data-view-component="true"><a href="/marui939/Abyss-Installer/releases/download/v1.2.3/Abyss-Installer-1.2.3-win-x64.exe">Abyss-Installer-1.2.3-win-x64.exe</a><span>no digest</span></li>
          <li class="Box-row" data-view-component="true"><a href="/marui939/Abyss-Installer/releases/download/v1.2.3/Abyss-Installer-1.2.3-win-x64.exe">Abyss-Installer-1.2.3-win-x64.exe</a><span>sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef</span></li>
        </ul>
        """;
        WebsiteAsset asset = Assert.Single(SelfUpdateWebsiteMetadata.ParseExpandedAssets(html, "v1.2.3"));
        Assert.Equal("Abyss-Installer-1.2.3-win-x64.exe", asset.Name);
        Assert.Equal(Sha, asset.Sha256);
        Assert.Equal("https://github.com/marui939/Abyss-Installer/releases/download/v1.2.3/Abyss-Installer-1.2.3-win-x64.exe", asset.DownloadUrl.AbsoluteUri);
    }

    [Fact]
    public void Release_page_detection_requires_release_marker_and_reads_prerelease_label()
    {
        string marker = "/marui939/Abyss-Installer/releases/expanded_assets/v1.3.0";
        Assert.Equal(ReleasePageKind.Stable, SelfUpdateWebsiteMetadata.DetectReleasePageKind($"<html>{marker}</html>", "v1.3.0"));
        Assert.Equal(ReleasePageKind.Prerelease, SelfUpdateWebsiteMetadata.DetectReleasePageKind($"<html>{marker}<span class=\"Label Label--warning\">Pre-release</span></html>", "v1.3.0"));
        Assert.Equal(ReleasePageKind.Unknown, SelfUpdateWebsiteMetadata.DetectReleasePageKind("<html>rate limited</html>", "v1.3.0"));
    }
}
