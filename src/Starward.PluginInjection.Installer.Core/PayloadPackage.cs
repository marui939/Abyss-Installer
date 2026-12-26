using System.Text.Json;

namespace Starward.PluginInjection.Installer;

public sealed class PayloadManifest
{
    public int SchemaVersion { get; set; }

    public string ProductVersion { get; set; } = "";

    public int FileCount { get; set; }

    public List<PayloadFileEntry> Files { get; set; } = [];

    public void Validate()
    {
        if (SchemaVersion != 1)
        {
            throw new InvalidDataException($"不支持的安装包清单版本：{SchemaVersion}。");
        }
        if (string.IsNullOrWhiteSpace(ProductVersion))
        {
            throw new InvalidDataException("安装包清单缺少 Starward 版本号。");
        }
        if (Files is null || Files.Count == 0 || FileCount != Files.Count)
        {
            throw new InvalidDataException("安装包清单的文件数量不一致。");
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (PayloadFileEntry? entry in Files)
        {
            if (entry is null)
            {
                throw new InvalidDataException("安装包清单包含空条目。");
            }
            entry.Path = PayloadPath.NormalizeRelative(entry.Path);
            if (!seen.Add(entry.Path))
            {
                throw new InvalidDataException($"安装包清单包含重复路径：{entry.Path}。");
            }
            if (entry.Length < 0)
            {
                throw new InvalidDataException($"安装包清单包含无效文件大小：{entry.Path}。");
            }
            if (entry.Sha256 is null || entry.Sha256.Length != 64 || !entry.Sha256.All(Uri.IsHexDigit))
            {
                throw new InvalidDataException($"安装包清单包含无效 SHA-256：{entry.Path}。");
            }
            entry.Sha256 = entry.Sha256.ToLowerInvariant();
        }
    }
}

public sealed class PayloadFileEntry
{
    public string Path { get; set; } = "";

    public long Length { get; set; }

    public string Sha256 { get; set; } = "";
}

internal static class PayloadPath
{
    private static readonly char[] InvalidFileNameChars = System.IO.Path.GetInvalidFileNameChars();

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static string NormalizeRelative(string? path)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidDataException("安装包包含空路径。");
        }
        string normalized = path.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':') || normalized.Contains('\0'))
        {
            throw new InvalidDataException($"安装包包含非法路径：{path}。");
        }
        if (normalized.Length > 240)
        {
            throw new InvalidDataException($"安装包路径过长：{path}。");
        }
        string[] segments = normalized.Split('/');
        foreach (string segment in segments)
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                throw new InvalidDataException($"安装包包含非法路径：{path}。");
            }
            if (segment.EndsWith('.') || segment.EndsWith(' ') || segment.IndexOfAny(InvalidFileNameChars) >= 0)
            {
                throw new InvalidDataException($"安装包包含非法文件名：{path}。");
            }
            int dot = segment.IndexOf('.');
            string deviceName = dot >= 0 ? segment[..dot] : segment;
            if (ReservedDeviceNames.Contains(deviceName))
            {
                throw new InvalidDataException($"安装包包含保留设备名：{path}。");
            }
        }
        return string.Join('/', segments);
    }

    public static string ToFullPath(string root, string normalizedRelativePath)
    {
        string rootFull = System.IO.Path.GetFullPath(root);
        string prefix = rootFull.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)
            + System.IO.Path.DirectorySeparatorChar;
        string relative = normalizedRelativePath.Replace('/', System.IO.Path.DirectorySeparatorChar);
        string full = System.IO.Path.GetFullPath(System.IO.Path.Combine(rootFull, relative));
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"路径越出目标目录：{normalizedRelativePath}。");
        }
        return full;
    }
}

public enum InstalledFileState
{
    Match,
    Different,
    Missing,
}

public sealed record InstalledFileComparison(string Path, InstalledFileState State, long ExistingLength, string? ExistingSha256);

public static class PayloadInspector
{
    private const int BufferSize = 1024 * 1024;

    public static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferSize, FileOptions.SequentialScan);
        byte[] hash = System.Security.Cryptography.SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static List<InstalledFileComparison> Inspect(string targetDirectory, PayloadManifest manifest)
    {
        var results = new List<InstalledFileComparison>(manifest.Files.Count);
        foreach (PayloadFileEntry entry in manifest.Files)
        {
            string fullPath = PayloadPath.ToFullPath(targetDirectory, entry.Path);
            if (!File.Exists(fullPath))
            {
                results.Add(new InstalledFileComparison(entry.Path, InstalledFileState.Missing, 0, null));
                continue;
            }
            try
            {
                long length = new FileInfo(fullPath).Length;
                string hash = ComputeSha256(fullPath);
                InstalledFileState state = length == entry.Length && string.Equals(hash, entry.Sha256, StringComparison.OrdinalIgnoreCase)
                    ? InstalledFileState.Match
                    : InstalledFileState.Different;
                results.Add(new InstalledFileComparison(entry.Path, state, length, hash));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                results.Add(new InstalledFileComparison(entry.Path, InstalledFileState.Different, 0, null));
            }
        }
        return results;
    }

    public static bool AllFilesMatch(string targetDirectory, PayloadManifest manifest)
    {
        try
        {
            return Inspect(targetDirectory, manifest).All(x => x.State == InstalledFileState.Match);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }
}

public sealed class PayloadPackage
{
    public const string ManifestResourceName = "Starward.PluginInjection.Installer.payload.manifest.json";
    public const string ArchiveResourceName = "Starward.PluginInjection.Installer.payload.zip";

    private readonly Func<Stream> _openArchive;

    public PayloadPackage(PayloadManifest manifest, Func<Stream> openArchive)
    {
        manifest.Validate();
        Manifest = manifest;
        _openArchive = openArchive;
    }

    public PayloadManifest Manifest { get; }

    public Stream OpenArchive()
    {
        Stream? stream = _openArchive();
        if (stream is null || !stream.CanRead)
        {
            throw new InvalidDataException("安装器缺少内置的 Starward 增强版文件。");
        }
        return stream;
    }

    public bool AllFilesMatch(string targetDirectory) => PayloadInspector.AllFilesMatch(targetDirectory, Manifest);

    public static PayloadPackage FromFiles(string manifestPath, Func<Stream> openArchive)
    {
        return new PayloadPackage(ParseManifest(File.ReadAllText(manifestPath)), openArchive);
    }

    public static PayloadPackage FromEmbedded(System.Reflection.Assembly assembly)
    {
        return FromResources(assembly, ManifestResourceName, ArchiveResourceName);
    }

    public static PayloadPackage FromResources(System.Reflection.Assembly assembly, string manifestResourceName, string archiveResourceName)
    {
        using Stream manifestStream = assembly.GetManifestResourceStream(manifestResourceName)
            ?? throw new InvalidDataException("安装器缺少内置的安装清单，请重新获取完整的安装器。");
        using var reader = new StreamReader(manifestStream);
        PayloadManifest manifest = ParseManifest(reader.ReadToEnd());
        return new PayloadPackage(manifest, () => assembly.GetManifestResourceStream(archiveResourceName)
            ?? throw new InvalidDataException("安装器缺少内置的安装文件，请重新获取完整的安装器。"));
    }

    public static PayloadManifest ParseManifest(string json)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
        PayloadManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<PayloadManifest>(json, options);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("安装清单格式无效。", ex);
        }
        if (manifest is null)
        {
            throw new InvalidDataException("安装清单为空。");
        }
        manifest.Validate();
        return manifest;
    }
}
