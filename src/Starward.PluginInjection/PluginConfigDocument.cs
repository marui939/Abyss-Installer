using System.Globalization;
using System.Text;

namespace Starward.PluginInjection;

public sealed class PluginConfigException : Exception
{
    public PluginConfigException(string message) : base(message) { }
}

public sealed class PluginConfigDocument
{
    private const string GeneralSection = "General";

    private readonly List<string> _lines;
    private readonly Dictionary<(string Section, string Key), int> _valueLines = new(new SectionKeyComparer());
    private readonly Dictionary<string, Dictionary<string, string>> _sections = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _hasBom;

    public string FilePath { get; }
    public string NewLine { get; }
    public IReadOnlyList<PluginOption> Options { get; }

    private PluginConfigDocument(string path, string text, bool hasBom, string newLine)
    {
        FilePath = path;
        _hasBom = hasBom;
        NewLine = newLine;
        _lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();

        string section = string.Empty;
        for (int i = 0; i < _lines.Count; i++)
        {
            string line = _lines[i];
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] is ';' or '#')
            {
                continue;
            }
            if (trimmed[0] == '[' && trimmed[^1] == ']')
            {
                section = trimmed[1..^1].Trim();
                if (!_sections.ContainsKey(section))
                {
                    _sections[section] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
                continue;
            }
            int equal = line.IndexOf('=');
            if (equal <= 0 || section.Length == 0)
            {
                continue;
            }
            string key = line[..equal].Trim();
            if (key.Length == 0)
            {
                continue;
            }
            _valueLines[(section, key)] = i;
            if (!_sections.TryGetValue(section, out Dictionary<string, string>? values))
            {
                values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                _sections[section] = values;
            }
            values[key] = line[(equal + 1)..].Trim();
        }

        var options = new List<PluginOption>();
        foreach ((string optionSection, Dictionary<string, string> values) in _sections)
        {
            if (optionSection.Equals(GeneralSection, StringComparison.OrdinalIgnoreCase)
                || !values.TryGetValue("Type", out string? rawType)
                || !values.TryGetValue("Value", out string? value))
            {
                continue;
            }
            PluginOptionKind kind = rawType.Trim().ToLowerInvariant() switch
            {
                "bool" => PluginOptionKind.Boolean,
                "int" => PluginOptionKind.Integer,
                "float" => PluginOptionKind.Float,
                "string" => PluginOptionKind.String,
                "key" => PluginOptionKind.Key,
                _ => PluginOptionKind.Unsupported,
            };
            values.TryGetValue("Name", out string? name);
            values.TryGetValue("help", out string? help);
            options.Add(new PluginOption(optionSection, "Value", string.IsNullOrWhiteSpace(name) ? optionSection : name, kind, value, help));
        }
        Options = options;
    }

    public static PluginConfigDocument Load(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        bool hasBom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
        }
        catch (DecoderFallbackException ex)
        {
            throw new PluginConfigException($"配置文件不是有效的 UTF-8：{ex.Message}");
        }
        string newLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return new PluginConfigDocument(path, text, hasBom, newLine);
    }

    public string? GetGeneral(string key)
    {
        return _sections.TryGetValue(GeneralSection, out Dictionary<string, string>? values)
            && values.TryGetValue(key, out string? value) ? value : null;
    }

    public void Save(IEnumerable<PluginOptionUpdate> updates)
    {
        var normalized = new List<(int Line, string Value)>();
        foreach (PluginOptionUpdate update in updates)
        {
            if (!_valueLines.TryGetValue((update.Section, update.Key), out int lineIndex))
            {
                throw new PluginConfigException($"配置节 [{update.Section}] 中不存在 {update.Key}。");
            }
            PluginOption option = Options.FirstOrDefault(x => x.Section.Equals(update.Section, StringComparison.OrdinalIgnoreCase))
                ?? throw new PluginConfigException($"配置节 [{update.Section}] 不是可编辑选项。");
            string value = Normalize(option.Kind, update.Value, option.DisplayName);
            normalized.Add((lineIndex, value));
        }

        if (normalized.Count == 0)
        {
            return;
        }
        foreach ((int lineIndex, string value) in normalized)
        {
            string line = _lines[lineIndex];
            int equal = line.IndexOf('=');
            int valueStart = equal + 1;
            while (valueStart < line.Length && char.IsWhiteSpace(line[valueStart]))
            {
                valueStart++;
            }
            _lines[lineIndex] = $"{line[..valueStart]}{value}";
        }

        string text = string.Join(NewLine, _lines);
        byte[] body = Encoding.UTF8.GetBytes(text);
        byte[] preamble = _hasBom ? Encoding.UTF8.Preamble.ToArray() : [];
        string tempPath = Path.Combine(Path.GetDirectoryName(FilePath)!, $".{Path.GetFileName(FilePath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (FileStream stream = new(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(preamble);
                stream.Write(body);
                stream.Flush(true);
            }
            File.Move(tempPath, FilePath, true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch { }
        }
    }

    private static string Normalize(PluginOptionKind kind, string raw, string displayName)
    {
        string value = raw.Trim();
        switch (kind)
        {
            case PluginOptionKind.Boolean:
                if (value is "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    return "1";
                }
                if (value is "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase))
                {
                    return "0";
                }
                throw new PluginConfigException($"“{displayName}”必须是开或关。");
            case PluginOptionKind.Integer:
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int integer))
                {
                    throw new PluginConfigException($"“{displayName}”必须是整数。");
                }
                return integer.ToString(CultureInfo.InvariantCulture);
            case PluginOptionKind.Float:
                if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float number)
                    || !float.IsFinite(number))
                {
                    throw new PluginConfigException($"“{displayName}”必须是有限的数字。");
                }
                return number.ToString("G", CultureInfo.InvariantCulture);
            case PluginOptionKind.Key:
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int key)
                    || key is < 0 or > 255)
                {
                    throw new PluginConfigException($"“{displayName}”必须是 0 到 255 之间的按键码。");
                }
                return key.ToString(CultureInfo.InvariantCulture);
            case PluginOptionKind.String:
                if (value.IndexOfAny(['\r', '\n', '\0']) >= 0)
                {
                    throw new PluginConfigException($"“{displayName}”不能包含换行或空字符。");
                }
                return value;
            default:
                throw new PluginConfigException($"“{displayName}”的类型不受支持，不能修改。");
        }
    }

    private sealed class SectionKeyComparer : IEqualityComparer<(string Section, string Key)>
    {
        public bool Equals((string Section, string Key) x, (string Section, string Key) y)
            => string.Equals(x.Section, y.Section, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Key, y.Key, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Section, string Key) obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Section), StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Key));
    }
}
