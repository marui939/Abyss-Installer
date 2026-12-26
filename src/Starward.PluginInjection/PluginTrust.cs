using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Starward.PluginInjection;

public sealed class TrustedPluginEntry
{
    public string FolderName { get; set; } = string.Empty;

    public string DllFileName { get; set; } = string.Empty;

    public string Sha256 { get; set; } = string.Empty;

    public string? Version { get; set; }
}

public sealed class PluginTrustManifest
{
    public int SchemaVersion { get; set; } = 1;

    public string PluginRoot { get; set; } = string.Empty;

    public List<TrustedPluginEntry> Plugins { get; set; } = [];
}

public sealed record PluginTrustCheck(bool IsTrusted, string? Error = null);

public static class PluginTrust
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public static string DefaultManifestPath => AbyssProgramData.TrustManifestPath;

    public static string ComputeSha256(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public static PluginTrustManifest? Load(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            string full = Path.GetFullPath(path);
            if (string.Equals(full, Path.GetFullPath(DefaultManifestPath), StringComparison.OrdinalIgnoreCase))
            {
                if (!OperatingSystem.IsWindows() || !AbyssProgramData.IsSecurePath(full, allowUsersRead: true))
                {
                    return null;
                }
            }
            PluginTrustManifest? manifest = JsonSerializer.Deserialize<PluginTrustManifest>(File.ReadAllText(full, Encoding.UTF8), JsonOptions);
            if (manifest is null || manifest.SchemaVersion != CurrentSchemaVersion || string.IsNullOrWhiteSpace(manifest.PluginRoot))
            {
                return null;
            }
            return manifest;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static void Save(string path, PluginTrustManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        manifest.SchemaVersion = CurrentSchemaVersion;
        string fullPath = Path.GetFullPath(path);
        bool isDefaultManifest = string.Equals(fullPath, Path.GetFullPath(DefaultManifestPath), StringComparison.OrdinalIgnoreCase);
        string? directory = Path.GetDirectoryName(fullPath);
        if (isDefaultManifest)
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("可信插件清单的受保护 ACL 仅在 Windows 上可用。");
            }
            AbyssProgramData.EnsureRoot();
        }
        else if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        string temp = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        string json = JsonSerializer.Serialize(manifest, JsonOptions);
        try
        {
            using (FileStream stream = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, fullPath, overwrite: true);
            if (isDefaultManifest)
            {
                AbyssProgramData.ProtectFile(fullPath, allowUsersRead: true);
                if (!AbyssProgramData.IsSecurePath(fullPath, allowUsersRead: true))
                {
                    throw new IOException("可信插件清单受保护 ACL 校验失败。");
                }
            }
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch { }
        }
    }

    public static PluginTrustCheck Check(string rootPath, InstalledPlugin plugin, PluginTrustManifest? manifest)
    {
        if (manifest is null)
        {
            return new PluginTrustCheck(false, "缺少可信插件清单，请重新运行深渊安装器封存当前插件版本。");
        }
        string root;
        string directory;
        try
        {
            root = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            directory = Path.GetFullPath(plugin.DirectoryPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex)
        {
            return new PluginTrustCheck(false, $"插件路径无效：{ex.Message}");
        }
        string manifestRoot = Path.GetFullPath(manifest.PluginRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.Equals(root, manifestRoot, StringComparison.OrdinalIgnoreCase))
        {
            return new PluginTrustCheck(false, "可信清单不是为当前插件目录封存的，请重新运行深渊安装器。");
        }
        if (string.IsNullOrWhiteSpace(plugin.Sha256))
        {
            return new PluginTrustCheck(false, "无法计算插件哈希。");
        }
        TrustedPluginEntry? entry = manifest.Plugins.FirstOrDefault(x =>
            string.Equals(x.FolderName, plugin.FolderName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.DllFileName, plugin.DeclaredFileName, StringComparison.OrdinalIgnoreCase));
        if (entry is null || entry.Sha256.Length != 64)
        {
            return new PluginTrustCheck(false, $"插件“{plugin.DisplayName}”的当前版本未受信任，请重新运行深渊安装器或显式信任此版本。");
        }
        byte[] expected = Encoding.ASCII.GetBytes(entry.Sha256.ToLowerInvariant());
        byte[] actual = Encoding.ASCII.GetBytes(plugin.Sha256.ToLowerInvariant());
        if (expected.Length != actual.Length || !CryptographicOperations.FixedTimeEquals(expected, actual))
        {
            return new PluginTrustCheck(false, $"插件“{plugin.DisplayName}”的 DLL 哈希与可信清单不一致，可能是未知版本或被替换。");
        }
        return new PluginTrustCheck(true);
    }
}
