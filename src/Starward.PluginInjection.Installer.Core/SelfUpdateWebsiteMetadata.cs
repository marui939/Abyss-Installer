using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Starward.PluginInjection.Installer;

public enum ReleasePageKind
{
    Unknown,
    Stable,
    Prerelease,
}

public sealed record WebsiteReleaseEntry(SelfUpdateVersion Version, string TagName, string Title, string Notes, Uri ReleaseUrl);

public sealed record WebsiteAsset(string Name, string Sha256, Uri DownloadUrl);

public static class SelfUpdateWebsiteMetadata
{
    private const string Repository = "marui939/Abyss-Installer";
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    public static IReadOnlyList<WebsiteReleaseEntry> ParseAtom(string xml)
    {
        XDocument document = XDocument.Parse(xml);
        XElement root = document.Root ?? throw new InvalidDataException("Releases Atom 为空。");
        if (root.Name != Atom + "feed")
        {
            throw new InvalidDataException("响应不是 Releases Atom。");
        }
        var results = new List<WebsiteReleaseEntry>();
        foreach (XElement entry in root.Elements(Atom + "entry"))
        {
            XElement? link = entry.Elements(Atom + "link").FirstOrDefault(x => string.Equals((string?)x.Attribute("rel") ?? "alternate", "alternate", StringComparison.OrdinalIgnoreCase));
            string? href = (string?)link?.Attribute("href");
            if (!Uri.TryCreate(href, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string prefix = $"/{Repository}/releases/tag/";
            if (!uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }
            string tag = Uri.UnescapeDataString(uri.AbsolutePath[prefix.Length..]).Trim('/');
            if (tag.Length == 0 || tag.Contains('/'))
            {
                continue;
            }
            SelfUpdateVersion? version = SelfUpdateService.ParseSemanticVersion(tag);
            if (version is null)
            {
                continue;
            }
            string title = entry.Element(Atom + "title")?.Value?.Trim() ?? "";
            string notes = HtmlToPlainText(entry.Element(Atom + "content")?.Value ?? "");
            results.Add(new WebsiteReleaseEntry(version, tag, title.Length == 0 ? tag : title, notes, uri));
        }
        return results;
    }

    public static ReleasePageKind DetectReleasePageKind(string html, string tag)
    {
        if (string.IsNullOrWhiteSpace(html) || string.IsNullOrWhiteSpace(tag))
        {
            return ReleasePageKind.Unknown;
        }
        bool looksLikeRelease = html.Contains($"/{Repository}/releases/tag/{tag}", StringComparison.OrdinalIgnoreCase)
            || html.Contains($"/{Repository}/releases/expanded_assets/{tag}", StringComparison.OrdinalIgnoreCase);
        if (!looksLikeRelease)
        {
            return ReleasePageKind.Unknown;
        }
        return Regex.IsMatch(html, @"<span\b[^>]*>\s*Pre-release\s*</span>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout)
            ? ReleasePageKind.Prerelease
            : ReleasePageKind.Stable;
    }

    public static IReadOnlyList<WebsiteAsset> ParseExpandedAssets(string html, string tag)
    {
        var results = new List<WebsiteAsset>();
        if (string.IsNullOrWhiteSpace(html) || string.IsNullOrWhiteSpace(tag))
        {
            return results;
        }
        MatchCollection rows = Regex.Matches(html, @"<li\b[^>]*class=""[^""]*\bBox-row\b[^""]*""[^>]*>.*?</li>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
        foreach (Match row in rows)
        {
            string value = row.Value;
            Match hrefMatch = Regex.Match(value, @"href=""(?<href>[^""]+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
            if (!hrefMatch.Success)
            {
                continue;
            }
            string href = WebUtility.HtmlDecode(hrefMatch.Groups["href"].Value);
            if (!href.StartsWith("/", StringComparison.Ordinal) || href.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }
            if (!Uri.TryCreate(new Uri("https://github.com"), href, out Uri? assetUri) || !assetUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string prefix = $"/{Repository}/releases/download/{tag}/";
            if (!assetUri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }
            string assetName = Uri.UnescapeDataString(assetUri.AbsolutePath[prefix.Length..]);
            if (assetName.Length == 0 || assetName.Contains('/') || assetName.Contains('\\') || !Path.GetFileName(assetName).Equals(assetName, StringComparison.Ordinal))
            {
                continue;
            }
            Match shaMatch = Regex.Match(value, @"sha256:(?<sha>[0-9a-fA-F]{64})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
            if (!shaMatch.Success)
            {
                continue;
            }
            Uri downloadUri = new($"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(assetName)}");
            results.Add(new WebsiteAsset(assetName, shaMatch.Groups["sha"].Value.ToLowerInvariant(), downloadUri));
        }
        return results;
    }

    public static string HtmlToPlainText(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return "";
        }
        string text = Regex.Replace(html, @"<(script|style)\b[^>]*>.*?</\1>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
        text = Regex.Replace(text, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
        text = Regex.Replace(text, @"<li\b[^>]*>", "• ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
        text = Regex.Replace(text, @"</(p|div|li|h[1-6]|ul|ol|pre|blockquote|tr)>", "\n", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
        text = Regex.Replace(text, @"<[^>]+>", "", RegexOptions.Singleline | RegexOptions.CultureInvariant, RegexTimeout);
        text = WebUtility.HtmlDecode(text).Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = text.Split('\n').Select(line => Regex.Replace(line, @"[ \t]+", " ").Trim()).ToArray();
        return Regex.Replace(string.Join("\n", lines), @"\n{3,}", "\n\n", RegexOptions.CultureInvariant, RegexTimeout).Trim();
    }
}
