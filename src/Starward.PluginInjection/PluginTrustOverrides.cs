using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Starward.PluginInjection;

public sealed class UserTrustedPluginEntry
{
    public string FolderName { get; set; } = string.Empty;

    public string DllFileName { get; set; } = string.Empty;

    public string Sha256 { get; set; } = string.Empty;

    public DateTimeOffset TrustedAtUtc { get; set; }
}

public sealed class UserRevokedPluginEntry
{
    public string FolderName { get; set; } = string.Empty;

    public string DllFileName { get; set; } = string.Empty;

    public string Sha256 { get; set; } = string.Empty;

    public DateTimeOffset RevokedAtUtc { get; set; }
}

public sealed class PluginTrustOverrideManifest
{
    public int SchemaVersion { get; set; } = 1;

    public string PluginRoot { get; set; } = string.Empty;

    public List<UserTrustedPluginEntry> Plugins { get; set; } = [];

    public List<UserRevokedPluginEntry> RevokedPlugins { get; set; } = [];
}

public static class PluginTrustOverrideStore
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static readonly Dictionary<string, object> PathLocks = new(StringComparer.OrdinalIgnoreCase);

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AbyssLauncher",
        "plugin-trust-overrides.json");

    public static PluginTrustOverrideManifest? Load(string? path = null)
    {
        string fullPath = Path.GetFullPath(path ?? DefaultPath);
        lock (GetSync(fullPath))
        {
            return LoadCore(fullPath);
        }
    }

    public static PluginTrustOverrideManifest? LoadDefault() => Load(DefaultPath);

    public static PluginOperationResult SetTrusted(string rootPath, InstalledPlugin plugin, bool trusted, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        if (!plugin.IsValid || string.IsNullOrWhiteSpace(plugin.Sha256) || plugin.Sha256.Length != 64 || !plugin.Sha256.All(Uri.IsHexDigit))
        {
            return new PluginOperationResult(false, "插件入口文件不可用，无法建立信任记录。");
        }
        if (!IsSafeName(plugin.FolderName) || !IsSafeName(plugin.DeclaredFileName))
        {
            return new PluginOperationResult(false, "插件目录或入口文件名无效。");
        }
        string root;
        try
        {
            root = NormalizeRoot(rootPath);
            if (root.Length == 0 || !Path.IsPathFullyQualified(root))
            {
                return new PluginOperationResult(false, "插件根目录无效。");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new PluginOperationResult(false, $"插件根目录无效：{ex.Message}");
        }
        string fullPath = Path.GetFullPath(path ?? DefaultPath);
        lock (GetSync(fullPath))
        {
            try
            {
                PluginTrustOverrideManifest manifest = LoadCore(fullPath) ?? new PluginTrustOverrideManifest { PluginRoot = root };
                if (!string.Equals(NormalizeRoot(manifest.PluginRoot), root, StringComparison.OrdinalIgnoreCase))
                {
                    manifest = new PluginTrustOverrideManifest { PluginRoot = root };
                }
                manifest.Plugins.RemoveAll(x => string.Equals(x.FolderName, plugin.FolderName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(x.DllFileName, plugin.DeclaredFileName, StringComparison.OrdinalIgnoreCase));
                manifest.RevokedPlugins.RemoveAll(x => string.Equals(x.FolderName, plugin.FolderName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(x.DllFileName, plugin.DeclaredFileName, StringComparison.OrdinalIgnoreCase));
                if (trusted)
                {
                    manifest.Plugins.Add(new UserTrustedPluginEntry
                    {
                        FolderName = plugin.FolderName,
                        DllFileName = plugin.DeclaredFileName,
                        Sha256 = plugin.Sha256.ToLowerInvariant(),
                        TrustedAtUtc = DateTimeOffset.UtcNow,
                    });
                }
                else
                {
                    manifest.RevokedPlugins.Add(new UserRevokedPluginEntry
                    {
                        FolderName = plugin.FolderName,
                        DllFileName = plugin.DeclaredFileName,
                        Sha256 = plugin.Sha256.ToLowerInvariant(),
                        RevokedAtUtc = DateTimeOffset.UtcNow,
                    });
                }
                SaveCore(fullPath, manifest);
                return new PluginOperationResult(true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return new PluginOperationResult(false, $"保存插件信任状态失败：{ex.Message}");
            }
        }
    }

    private static PluginTrustOverrideManifest? LoadCore(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath))
            {
                return null;
            }
            PluginTrustOverrideManifest? manifest = JsonSerializer.Deserialize<PluginTrustOverrideManifest>(File.ReadAllText(fullPath, Encoding.UTF8), JsonOptions);
            if (manifest is null || manifest.SchemaVersion != CurrentSchemaVersion || string.IsNullOrWhiteSpace(manifest.PluginRoot))
            {
                return null;
            }
            string root = NormalizeRoot(manifest.PluginRoot);
            if (root.Length == 0 || !Path.IsPathFullyQualified(root))
            {
                return null;
            }
            manifest.PluginRoot = root;
            manifest.Plugins = manifest.Plugins.Where(IsValidEntry).ToList();
            manifest.RevokedPlugins = (manifest.RevokedPlugins ?? []).Where(IsValidEntry).ToList();
            return manifest;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void SaveCore(string fullPath, PluginTrustOverrideManifest manifest)
    {
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        string temp = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(JsonSerializer.Serialize(manifest, JsonOptions));
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, fullPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { }
        }
    }

    private static bool IsValidEntry(UserTrustedPluginEntry entry)
    {
        return IsSafeName(entry.FolderName)
            && IsSafeName(entry.DllFileName)
            && entry.Sha256.Length == 64
            && entry.Sha256.All(Uri.IsHexDigit);
    }

    private static bool IsValidEntry(UserRevokedPluginEntry entry)
    {
        return IsSafeName(entry.FolderName)
            && IsSafeName(entry.DllFileName)
            && entry.Sha256.Length == 64
            && entry.Sha256.All(Uri.IsHexDigit);
    }

    private static bool IsSafeName(string? name)
    {
        return !string.IsNullOrWhiteSpace(name)
            && Path.GetFileName(name) == name
            && name is not "." and not ".."
            && name.IndexOfAny(['/', '\\', ':']) < 0;
    }

    internal static string NormalizeRoot(string root)
    {
        return Path.GetFullPath(root.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static object GetSync(string fullPath)
    {
        lock (PathLocks)
        {
            if (!PathLocks.TryGetValue(fullPath, out object? sync))
            {
                sync = new object();
                PathLocks[fullPath] = sync;
            }
            return sync;
        }
    }
}
