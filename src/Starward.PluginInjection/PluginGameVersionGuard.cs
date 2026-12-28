using System.Globalization;

namespace Starward.PluginInjection;

public enum PluginGameVersionSupport
{
    Unspecified,
    Supported,
    Unsupported,
    Malformed,
    Unknown,
}

public sealed record PluginGameVersionStatus(PluginGameVersionSupport Support, string GameVersion, string DeclaredRule, string InvalidSegment = "", bool Ignored = false)
{
    public bool IsVersionMismatch => Support is PluginGameVersionSupport.Unsupported or PluginGameVersionSupport.Malformed;

    public bool IsBlocked => !Ignored && IsVersionMismatch;

    public string BlockMessage => Ignored ? string.Empty : Support switch
    {
        PluginGameVersionSupport.Unsupported => $"当前游戏版本 {GameVersion} 不在插件支持范围（{DeclaredRule}）内。",
        PluginGameVersionSupport.Malformed => $"插件的游戏版本支持规则无效：{DeclaredRule}（{InvalidSegment}）",
        _ => string.Empty,
    };
}

public static class PluginGameVersionGuard
{
    public const string RuleKey = "GameVersion";

    private static readonly string[] SupportRuleKeys = ["GameVersion", "SupportedGameVersions", "GameVersions", "游戏版本", "支持游戏版本"];

    public static PluginGameVersionStatus Evaluate(string? rawRule, string? gameVersion, bool ignoreRestriction = false)
    {
        PluginGameVersionStatus status = EvaluateCore(rawRule, gameVersion);
        return ignoreRestriction ? status with { Ignored = true } : status;
    }

    private static PluginGameVersionStatus EvaluateCore(string? rawRule, string? gameVersion)
    {
        string versionText = gameVersion?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(rawRule))
        {
            return new PluginGameVersionStatus(PluginGameVersionSupport.Unspecified, versionText, string.Empty);
        }
        string ruleText = rawRule.Trim();
        if (!PluginGameVersionRequirement.TryParse(ruleText, out PluginGameVersionRequirement? requirement, out string invalidSegment))
        {
            return new PluginGameVersionStatus(PluginGameVersionSupport.Malformed, versionText, ruleText, invalidSegment);
        }
        if (versionText.Length == 0 || !PluginGameVersion.TryParseGameVersion(versionText, out PluginGameVersion version))
        {
            return new PluginGameVersionStatus(PluginGameVersionSupport.Unknown, versionText, ruleText);
        }
        if (!requirement!.IsSatisfiedBy(version))
        {
            return new PluginGameVersionStatus(PluginGameVersionSupport.Unsupported, versionText, ruleText);
        }
        return new PluginGameVersionStatus(PluginGameVersionSupport.Supported, versionText, ruleText);
    }

    public static string? ReadSupportRule(PluginConfigDocument document)
    {
        foreach (string key in SupportRuleKeys)
        {
            string? value = document.GetGeneral(key);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }
        return null;
    }

    public static string? ReadSupportRule(string? configPath)
    {
        if (string.IsNullOrEmpty(configPath) || !File.Exists(configPath))
        {
            return null;
        }
        try
        {
            return ReadSupportRule(PluginConfigDocument.Load(configPath));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 读取游戏安装目录下 config.ini 的 [General] game_version。
    /// </summary>
    public static string ReadGameVersion(string? gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return string.Empty;
        }
        try
        {
            string path = Path.Combine(gameDirectory, "config.ini");
            if (!File.Exists(path))
            {
                return string.Empty;
            }
            string? section = null;
            foreach (string rawLine in File.ReadLines(path))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] is ';' or '#')
                {
                    continue;
                }
                if (line[0] == '[' && line[^1] == ']')
                {
                    section = line[1..^1].Trim();
                    continue;
                }
                if (section is not null && !section.Equals("General", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                int equal = line.IndexOf('=');
                if (equal <= 0)
                {
                    continue;
                }
                if (line[..equal].Trim().Equals("game_version", StringComparison.OrdinalIgnoreCase))
                {
                    return line[(equal + 1)..].Trim();
                }
            }
        }
        catch (Exception)
        {
        }
        return string.Empty;
    }
}

internal readonly struct PluginGameVersion
{
    private const int MaxPrecision = 4;

    private readonly int _first;
    private readonly int _second;
    private readonly int _third;
    private readonly int _fourth;

    public int Precision { get; }

    public bool IsValid => Precision > 0;

    private PluginGameVersion(int first, int second, int third, int fourth, int precision)
    {
        _first = first;
        _second = second;
        _third = third;
        _fourth = fourth;
        Precision = precision;
    }

    public static bool TryParse(string? text, out PluginGameVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        string value = text.Trim();
        if (value.Length > 1)
        {
            char c = value[0];
            if ((c == 'V' || c == 'v') && char.IsAsciiDigit(value[1]))
            {
                value = value[1..].TrimStart();
            }
        }
        string[] segments = value.Split('.');
        if (segments.Length == 0 || segments.Length > MaxPrecision)
        {
            return false;
        }
        Span<int> parts = stackalloc int[MaxPrecision];
        int count = 0;
        for (int i = 0; i < segments.Length; i++)
        {
            string segment = segments[i].Trim();
            if (segment.Length == 0)
            {
                return false;
            }
            if (IsWildcard(segment))
            {
                if (i == segments.Length - 1)
                {
                    break;
                }
                return false;
            }
            int digits = CountLeadingDigits(segment);
            if (digits == 0)
            {
                return false;
            }
            if (digits != segment.Length && i != segments.Length - 1)
            {
                return false;
            }
            if (!int.TryParse(segment[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number > 9999)
            {
                return false;
            }
            parts[count++] = number;
        }
        if (count == 0)
        {
            return false;
        }
        version = new PluginGameVersion(parts[0], count > 1 ? parts[1] : 0, count > 2 ? parts[2] : 0, count > 3 ? parts[3] : 0, count);
        return true;
    }

    public static bool TryParseGameVersion(string? text, out PluginGameVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        if (TryParse(text, out version))
        {
            return true;
        }
        string value = text.Trim();
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsAsciiDigit(value[i]) && TryParse(value[i..], out version))
            {
                return true;
            }
        }
        return false;
    }

    public int ComponentAt(int index) => index switch
    {
        0 => _first,
        1 => _second,
        2 => _third,
        _ => _fourth,
    };

    public int CompareTo(PluginGameVersion other)
    {
        if (!IsValid || !other.IsValid)
        {
            return 0;
        }
        int count = Math.Min(Precision, other.Precision);
        for (int i = 0; i < count; i++)
        {
            int result = ComponentAt(i).CompareTo(other.ComponentAt(i));
            if (result != 0)
            {
                return result;
            }
        }
        return 0;
    }

    private static bool IsWildcard(string segment) => segment is "*" or "x" or "X";

    private static int CountLeadingDigits(string segment)
    {
        int i = 0;
        while (i < segment.Length && char.IsAsciiDigit(segment[i]))
        {
            i++;
        }
        return i;
    }
}

internal readonly struct PluginGameVersionCondition
{
    private readonly PluginGameVersion _lower;
    private readonly PluginGameVersion _upper;
    private readonly bool _hasLower;
    private readonly bool _hasUpper;
    private readonly bool _lowerInclusive;
    private readonly bool _upperInclusive;

    private PluginGameVersionCondition(PluginGameVersion lower, bool hasLower, bool lowerInclusive, PluginGameVersion upper, bool hasUpper, bool upperInclusive)
    {
        _lower = lower;
        _hasLower = hasLower;
        _lowerInclusive = lowerInclusive;
        _upper = upper;
        _hasUpper = hasUpper;
        _upperInclusive = upperInclusive;
    }

    public static PluginGameVersionCondition Any() => default;

    public static PluginGameVersionCondition Exact(PluginGameVersion version) => new(version, true, true, version, true, true);

    public static PluginGameVersionCondition Between(PluginGameVersion lower, PluginGameVersion upper) => new(lower, true, true, upper, true, true);

    public static PluginGameVersionCondition AtLeast(PluginGameVersion version) => new(version, true, true, default, false, false);

    public static PluginGameVersionCondition GreaterThan(PluginGameVersion version) => new(version, true, false, default, false, false);

    public static PluginGameVersionCondition AtMost(PluginGameVersion version) => new(default, false, false, version, true, true);

    public static PluginGameVersionCondition LessThan(PluginGameVersion version) => new(default, false, false, version, true, false);

    public bool IsSatisfiedBy(PluginGameVersion version)
    {
        if (!version.IsValid)
        {
            return false;
        }
        if (_hasLower)
        {
            int compare = version.CompareTo(_lower);
            if (compare < 0 || (compare == 0 && !_lowerInclusive))
            {
                return false;
            }
        }
        if (_hasUpper)
        {
            int compare = version.CompareTo(_upper);
            if (compare > 0 || (compare == 0 && !_upperInclusive))
            {
                return false;
            }
        }
        return true;
    }
}

internal sealed class PluginGameVersionRequirement
{
    private enum ComparisonKind
    {
        Exact,
        AtLeast,
        GreaterThan,
        AtMost,
        LessThan,
    }

    private static readonly char[] OrSeparators = [',', '，', '、', ';', '；', '|', '\n', '\r', '\t'];
    private static readonly char[] AndSeparators = ['&', '＆'];
    private static readonly string[] ExclusionPrefixes = ["!", "！", "exclude", "except", "not", "不支持", "排除", "除了", "不含"];
    private static readonly string[] AnyKeywords = ["*", "any", "all", "anything", "全部", "所有", "任意", "全版本", "通用"];
    private static readonly (string Token, ComparisonKind Kind)[] ComparisonPrefixes =
    [
        (">=", ComparisonKind.AtLeast), ("=>", ComparisonKind.AtLeast), ("≥", ComparisonKind.AtLeast),
        ("<=", ComparisonKind.AtMost), ("=<", ComparisonKind.AtMost), ("≤", ComparisonKind.AtMost),
        ("==", ComparisonKind.Exact), (">", ComparisonKind.GreaterThan), ("<", ComparisonKind.LessThan),
        ("＞", ComparisonKind.GreaterThan), ("＜", ComparisonKind.LessThan), ("=", ComparisonKind.Exact),
    ];
    private static readonly string[] RangeSeparators = ["..", "~", "～", "-", "－", "–", "—", " to ", "到", "至"];

    private readonly PluginGameVersionCondition[][] _groups;
    private readonly PluginGameVersionCondition[] _exclusions;

    public string Raw { get; }

    private PluginGameVersionRequirement(string raw, PluginGameVersionCondition[][] groups, PluginGameVersionCondition[] exclusions)
    {
        Raw = raw;
        _groups = groups;
        _exclusions = exclusions;
    }

    public static bool TryParse(string? text, out PluginGameVersionRequirement? requirement, out string invalidSegment)
    {
        requirement = null;
        invalidSegment = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        string original = text.Trim();
        string normalized = original
            .Replace("或者", ",", StringComparison.Ordinal).Replace("或", ",", StringComparison.Ordinal)
            .Replace("并且", "&", StringComparison.Ordinal).Replace("且", "&", StringComparison.Ordinal)
            .Replace("排除", ",排除", StringComparison.Ordinal).Replace("除了", ",除了", StringComparison.Ordinal)
            .Replace("不含", ",不含", StringComparison.Ordinal).Replace("不支持", ",不支持", StringComparison.Ordinal)
            .Replace(" except ", ", except ", StringComparison.OrdinalIgnoreCase)
            .Replace(" exclude ", ", exclude ", StringComparison.OrdinalIgnoreCase)
            .Replace(" not ", ", not ", StringComparison.OrdinalIgnoreCase)
            .Replace("!", ",!", StringComparison.Ordinal).Replace("！", ",！", StringComparison.Ordinal);

        var groups = new List<PluginGameVersionCondition[]>();
        var exclusions = new List<PluginGameVersionCondition>();
        int total = 0;
        foreach (string groupText in normalized.Split(OrSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            var group = new List<PluginGameVersionCondition>();
            foreach (string conditionText in groupText.Split(AndSeparators, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = conditionText.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }
                if (!TryParseCondition(trimmed, out PluginGameVersionCondition condition, out bool excluded))
                {
                    invalidSegment = trimmed;
                    return false;
                }
                total++;
                if (excluded)
                {
                    exclusions.Add(condition);
                }
                else
                {
                    group.Add(condition);
                }
            }
            if (group.Count > 0)
            {
                groups.Add(group.ToArray());
            }
        }
        if (total == 0)
        {
            invalidSegment = original;
            return false;
        }
        requirement = new PluginGameVersionRequirement(original, groups.ToArray(), exclusions.ToArray());
        return true;
    }

    public bool IsSatisfiedBy(PluginGameVersion version)
    {
        if (!version.IsValid)
        {
            return false;
        }
        foreach (PluginGameVersionCondition condition in _exclusions)
        {
            if (condition.IsSatisfiedBy(version))
            {
                return false;
            }
        }
        if (_groups.Length == 0)
        {
            return true;
        }
        foreach (PluginGameVersionCondition[] group in _groups)
        {
            bool ok = true;
            foreach (PluginGameVersionCondition condition in group)
            {
                if (!condition.IsSatisfiedBy(version))
                {
                    ok = false;
                    break;
                }
            }
            if (ok)
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryParseCondition(string segment, out PluginGameVersionCondition condition, out bool excluded)
    {
        condition = default;
        excluded = false;
        string text = segment;
        foreach (string prefix in ExclusionPrefixes)
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                excluded = true;
                text = text[prefix.Length..];
                break;
            }
        }
        text = text.Trim();
        if (text.Length == 0)
        {
            return false;
        }
        if (AnyKeywords.Any(keyword => string.Equals(keyword, text, StringComparison.OrdinalIgnoreCase)))
        {
            condition = PluginGameVersionCondition.Any();
            return true;
        }
        foreach ((string token, ComparisonKind kind) in ComparisonPrefixes)
        {
            if (text.StartsWith(token, StringComparison.Ordinal))
            {
                if (!PluginGameVersion.TryParse(text[token.Length..].Trim(), out PluginGameVersion version))
                {
                    return false;
                }
                condition = kind switch
                {
                    ComparisonKind.AtLeast => PluginGameVersionCondition.AtLeast(version),
                    ComparisonKind.GreaterThan => PluginGameVersionCondition.GreaterThan(version),
                    ComparisonKind.AtMost => PluginGameVersionCondition.AtMost(version),
                    ComparisonKind.LessThan => PluginGameVersionCondition.LessThan(version),
                    _ => PluginGameVersionCondition.Exact(version),
                };
                return true;
            }
        }
        if (text.EndsWith('+'))
        {
            if (!PluginGameVersion.TryParse(text[..^1].Trim(), out PluginGameVersion version))
            {
                return false;
            }
            condition = PluginGameVersionCondition.AtLeast(version);
            return true;
        }
        (int index, int length) = FindRangeSeparator(text);
        if (index >= 0)
        {
            string lowerText = text[..index].Trim();
            string upperText = text[(index + length)..].Trim();
            if (lowerText.Length == 0 && upperText.Length == 0)
            {
                return false;
            }
            if (lowerText.Length == 0)
            {
                if (!PluginGameVersion.TryParse(upperText, out PluginGameVersion upper))
                {
                    return false;
                }
                condition = PluginGameVersionCondition.AtMost(upper);
                return true;
            }
            if (upperText.Length == 0)
            {
                if (!PluginGameVersion.TryParse(lowerText, out PluginGameVersion lower))
                {
                    return false;
                }
                condition = PluginGameVersionCondition.AtLeast(lower);
                return true;
            }
            if (!PluginGameVersion.TryParse(lowerText, out PluginGameVersion low) || !PluginGameVersion.TryParse(upperText, out PluginGameVersion high) || low.CompareTo(high) > 0)
            {
                return false;
            }
            condition = PluginGameVersionCondition.Between(low, high);
            return true;
        }
        if (!PluginGameVersion.TryParse(text, out PluginGameVersion exact))
        {
            return false;
        }
        condition = PluginGameVersionCondition.Exact(exact);
        return true;
    }

    private static (int Index, int Length) FindRangeSeparator(string text)
    {
        int index = -1;
        int length = 0;
        foreach (string separator in RangeSeparators)
        {
            int found = text.IndexOf(separator, StringComparison.OrdinalIgnoreCase);
            if (found >= 0 && (index < 0 || found <= index) && (found != index || separator.Length > length))
            {
                index = found;
                length = separator.Length;
            }
        }
        return (index, length);
    }
}
