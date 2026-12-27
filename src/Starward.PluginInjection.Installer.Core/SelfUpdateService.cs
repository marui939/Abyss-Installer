using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Starward.PluginInjection.Installer;

public enum SelfUpdateChannel
{
    Stable,
    Preview,
}

public enum SelfUpdateStage
{
    ProbingMirrors,
    Downloading,
    Verifying,
}

public sealed record UpdateRelease(
    Version Version,
    string VersionText,
    string TagName,
    string Title,
    string Notes,
    string ReleaseUrl,
    string AssetName,
    Uri DownloadUrl,
    long AssetSize,
    string Sha256)
{
    public bool IsPrerelease { get; init; }
}

public sealed record MirrorEndpoint(string Name, string Prefix);

public sealed record MirrorSpeedResult(MirrorEndpoint Mirror, bool Success, double BytesPerSecond, int BytesRead, TimeSpan Elapsed, string? Error);

public sealed record SelfUpdateProgress(SelfUpdateStage Stage, int Percent, string Message, string? Detail = null);

public sealed class SelfUpdateException : Exception
{
    public SelfUpdateException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

public sealed record SelfUpdateOptions
{
    public SelfUpdateChannel Channel { get; init; } = SelfUpdateChannel.Stable;

    public Uri FeedUri { get; init; } = new(SelfUpdateService.ApiUrl);

    public TimeSpan FeedTimeout { get; init; } = TimeSpan.FromSeconds(9);

    public TimeSpan FallbackTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan MirrorProbeTimeout { get; init; } = TimeSpan.FromSeconds(12);

    public TimeSpan DownloadIdleTimeout { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan DownloadAttemptTimeout { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan DownloadSessionTimeout { get; init; } = TimeSpan.FromMinutes(15);

    public TimeSpan CacheTtl { get; init; } = TimeSpan.FromHours(6);

    public string? DownloadRoot { get; init; }

    public string? StateFilePath { get; init; }

    public Func<DateTimeOffset> UtcNow { get; init; } = static () => DateTimeOffset.UtcNow;

    public IReadOnlyList<MirrorEndpoint> Mirrors { get; init; } = SelfUpdateService.Mirrors;
}

public sealed class SelfUpdateVersion : IComparable<SelfUpdateVersion>
{
    public SelfUpdateVersion(int major, int minor, int patch, int revision = 0, string? prerelease = null, string? buildMetadata = null)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        Revision = revision;
        Prerelease = prerelease;
        BuildMetadata = buildMetadata;
    }

    public int Major { get; }

    public int Minor { get; }

    public int Patch { get; }

    public int Revision { get; }

    public string? Prerelease { get; }

    public string? BuildMetadata { get; }

    public Version ToVersion() => new(Major, Minor, Patch, Revision);

    public string ToNormalizedString()
    {
        string core = $"{Major}.{Minor}.{Patch}" + (Revision > 0 ? $".{Revision}" : "");
        return Prerelease is null ? core : $"{core}-{Prerelease}";
    }

    public static bool TryParse(string? text, out SelfUpdateVersion? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        string value = text.Trim();
        if (value.StartsWith('v') || value.StartsWith('V'))
        {
            value = value[1..];
        }
        string? build = null;
        int plus = value.IndexOf('+');
        if (plus >= 0)
        {
            build = value[(plus + 1)..];
            value = value[..plus];
            if (!AreValidIdentifiers(build, allowLeadingZeroNumeric: true))
            {
                return false;
            }
        }
        string? prerelease = null;
        int dash = value.IndexOf('-');
        if (dash >= 0)
        {
            prerelease = value[(dash + 1)..];
            value = value[..dash];
            if (!AreValidIdentifiers(prerelease, allowLeadingZeroNumeric: false))
            {
                return false;
            }
        }
        string[] parts = value.Split('.');
        if (parts.Length is < 2 or > 4)
        {
            return false;
        }
        int[] numbers = new int[4];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]) || numbers[i] < 0)
            {
                return false;
            }
        }
        version = new SelfUpdateVersion(numbers[0], numbers[1], numbers[2], numbers[3], prerelease, build);
        return true;
    }

    public int CompareTo(SelfUpdateVersion? other)
    {
        if (other is null)
        {
            return 1;
        }
        int result = Major.CompareTo(other.Major);
        if (result != 0) return result;
        result = Minor.CompareTo(other.Minor);
        if (result != 0) return result;
        result = Patch.CompareTo(other.Patch);
        if (result != 0) return result;
        result = Revision.CompareTo(other.Revision);
        if (result != 0) return result;
        if (Prerelease is null)
        {
            return other.Prerelease is null ? 0 : 1;
        }
        if (other.Prerelease is null)
        {
            return -1;
        }
        string[] left = Prerelease.Split('.');
        string[] right = other.Prerelease.Split('.');
        for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            bool leftNumeric = int.TryParse(left[i], NumberStyles.None, CultureInfo.InvariantCulture, out int leftNumber);
            bool rightNumeric = int.TryParse(right[i], NumberStyles.None, CultureInfo.InvariantCulture, out int rightNumber);
            if (leftNumeric && rightNumeric)
            {
                result = leftNumber.CompareTo(rightNumber);
            }
            else if (leftNumeric != rightNumeric)
            {
                result = leftNumeric ? -1 : 1;
            }
            else
            {
                result = string.CompareOrdinal(left[i], right[i]);
            }
            if (result != 0)
            {
                return result;
            }
        }
        return left.Length.CompareTo(right.Length);
    }

    private static bool AreValidIdentifiers(string value, bool allowLeadingZeroNumeric)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }
        foreach (string identifier in value.Split('.'))
        {
            if (identifier.Length == 0 || !identifier.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            {
                return false;
            }
            if (!allowLeadingZeroNumeric && identifier.Length > 1 && identifier[0] == '0' && identifier.All(char.IsAsciiDigit))
            {
                return false;
            }
        }
        return true;
    }
}

public static class SelfUpdateService
{
    public const string Repository = "marui939/Abyss-Installer";
    public const string ReleasesPage = "https://github.com/marui939/Abyss-Installer/releases";
    public const string ApiUrl = "https://api.github.com/repos/marui939/Abyss-Installer/releases?per_page=30";
    public static string UpdateAssetName => SelfUpdateReleaseContract.CanonicalAssetName;
    private const int ProbeBytes = 256 * 1024;

    // Release metadata and digests must come from GitHub over TLS. Third-party mirrors are transport-only.
    public static IReadOnlyList<string> ReleaseFeedUrls { get; } = [ApiUrl];

    public static IReadOnlyList<MirrorEndpoint> Mirrors { get; } =
    [
        new("gh-proxy.com", "https://gh-proxy.com/"),
        new("xsadwsd.kdns.fr", "https://xsadwsd.kdns.fr/"),
        new("fastgit.cc", "https://fastgit.cc/"),
        new("ghproxy.net", "https://ghproxy.net/"),
        new("edgeone.gh-proxy.org", "https://edgeone.gh-proxy.org/"),
        new("hk.gh-proxy.org", "https://hk.gh-proxy.org/"),
        new("cdn.gh-proxy.org", "https://cdn.gh-proxy.org/"),
        new("GitHub 直连", ""),
    ];

    public static Version NormalizeVersion(Version version) => new(version.Major, version.Minor, Math.Max(version.Build, 0), Math.Max(version.Revision, 0));

    public static int GetUpdateAssetPriority(string? assetName)
    {
        if (string.IsNullOrEmpty(assetName))
        {
            return -1;
        }
        if (assetName.Equals(UpdateAssetName, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }
        if (assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && assetName.Contains("win-x64", StringComparison.OrdinalIgnoreCase)
            && assetName.StartsWith("Abyss-Installer-", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }
        return -1;
    }

    public static Version? ParseVersion(string? text)
    {
        return SelfUpdateVersion.TryParse(text, out SelfUpdateVersion? version) ? version!.ToVersion() : null;
    }

    public static SelfUpdateVersion? ParseSemanticVersion(string? text)
    {
        return SelfUpdateVersion.TryParse(text, out SelfUpdateVersion? version) ? version : null;
    }

    public static UpdateRelease? ParseLatestRelease(string json, Version currentVersion, SelfUpdateChannel channel = SelfUpdateChannel.Stable)
    {
        return ParseLatestRelease(json, CurrentVersion(currentVersion), channel);
    }

    public static UpdateRelease? ParseLatestRelease(string json, SelfUpdateVersion current, SelfUpdateChannel channel = SelfUpdateChannel.Stable)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Release 元数据不是数组。");
        }
        UpdateRelease? best = null;
        SelfUpdateVersion? bestVersion = null;
        foreach (JsonElement release in document.RootElement.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out JsonElement draft) && draft.ValueKind == JsonValueKind.True)
            {
                continue;
            }
            bool prereleaseFlag = release.TryGetProperty("prerelease", out JsonElement prerelease) && prerelease.ValueKind == JsonValueKind.True;
            string tag = release.TryGetProperty("tag_name", out JsonElement tagElement) ? tagElement.GetString() ?? "" : "";
            SelfUpdateVersion? version = ParseSemanticVersion(tag);
            bool isPrerelease = prereleaseFlag || version?.Prerelease is not null;
            if (version is null || version.CompareTo(current) <= 0 || (channel == SelfUpdateChannel.Stable && isPrerelease))
            {
                continue;
            }
            if (!release.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            string notes = release.TryGetProperty("body", out JsonElement body) ? body.GetString() ?? "" : "";
            string title = release.TryGetProperty("name", out JsonElement name) ? name.GetString() ?? tag : tag;
            string releaseUrl = release.TryGetProperty("html_url", out JsonElement html) ? html.GetString() ?? ReleasesPage : ReleasesPage;
            JsonElement? selected = null;
            int selectedPriority = int.MaxValue;
            string selectedName = "";
            Uri? selectedDownloadUri = null;
            long selectedSize = 0;
            string selectedSha = "";
            foreach (JsonElement asset in assets.EnumerateArray())
            {
                string assetName = asset.TryGetProperty("name", out JsonElement assetNameElement) ? assetNameElement.GetString() ?? "" : "";
                int priority = GetUpdateAssetPriority(assetName);
                if (priority < 0 || priority >= selectedPriority)
                {
                    continue;
                }
                string urlValue = asset.TryGetProperty("browser_download_url", out JsonElement url) ? url.GetString() ?? "" : "";
                if (!Uri.TryCreate(urlValue, UriKind.Absolute, out Uri? downloadUri) || downloadUri.Scheme != Uri.UriSchemeHttps)
                {
                    continue;
                }
                long size = asset.TryGetProperty("size", out JsonElement sizeElement) && sizeElement.TryGetInt64(out long parsedSize) ? parsedSize : 0;
                string digest = asset.TryGetProperty("digest", out JsonElement digestElement) ? digestElement.GetString() ?? "" : "";
                string sha = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..].ToLowerInvariant() : "";
                if (size <= 16 * 1024 || sha.Length != 64 || !sha.All(Uri.IsHexDigit))
                {
                    continue;
                }
                selected = asset;
                selectedPriority = priority;
                selectedName = assetName;
                selectedDownloadUri = downloadUri;
                selectedSize = size;
                selectedSha = sha;
                if (priority == 0)
                {
                    break;
                }
            }
            if (selected is null)
            {
                continue;
            }
            if (best is null || version.CompareTo(bestVersion) > 0)
            {
                best = new UpdateRelease(version.ToVersion(), version.ToNormalizedString(), tag, title, notes, releaseUrl, selectedName, selectedDownloadUri!, selectedSize, selectedSha)
                {
                    IsPrerelease = isPrerelease,
                };
                bestVersion = version;
            }
        }
        return best;
    }

    public static Uri GetMirrorUrl(MirrorEndpoint mirror, UpdateRelease release)
    {
        return string.IsNullOrEmpty(mirror.Prefix) ? release.DownloadUrl : new Uri(mirror.Prefix + release.DownloadUrl.AbsoluteUri);
    }

    public static SelfUpdateVersion CurrentVersion(Version? assemblyVersion = null)
    {
        Version normalized = NormalizeVersion(assemblyVersion ?? new Version(1, 0, 0, 0));
        return new SelfUpdateVersion(normalized.Major, normalized.Minor, normalized.Build, normalized.Revision);
    }

    public static SelfUpdateVersion ResolveCurrentVersion(string? informationalVersion, Version? assemblyVersion)
    {
        SelfUpdateVersion? parsed = ParseSemanticVersion(informationalVersion);
        return parsed ?? CurrentVersion(assemblyVersion);
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond >= 1024 * 1024)
        {
            return $"{bytesPerSecond / (1024 * 1024):0.0} MB/s";
        }
        return $"{bytesPerSecond / 1024:0} KB/s";
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1024 * 1024)
        {
            return $"{bytes / 1048576.0:0.0} MB";
        }
        return $"{bytes / 1024.0:0} KB";
    }

    internal static string Sha256(Stream stream)
    {
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
