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

public enum PluginTrustSource
{
    None,
    SealedManifest,
    UserOverride,
    DefaultTrusted,
}

public sealed record PluginTrustCheck(bool IsTrusted, string? Error = null)
{
    public PluginTrustSource Source { get; init; }

    public bool IsManifestTrusted { get; init; }

    public bool IsUserTrusted { get; init; }

    public bool IsDefaultTrusted { get; init; }
}

public static class PluginTrustDefaults
{
    private sealed record DefaultTrustedEntry(string FolderName, string DllFileName, string Sha256);

    private static readonly DefaultTrustedEntry[] Entries =
    [
        new("Autopickup", "Autopickup.dll", "2d399f3c282513d4cf7299b684b1d1940a4fb4b6e8bf24e39834f0d7dbd69807"),
        new("Autopickup", "Autopickup.dll", "6cd9b2cac2f6a187e9d9f8daf348e0bdb4c4adb02c0f2da473cd748fbb79b327"),
        new("FPS", "FPS.dll", "31ae02ffb0f37b1443423aa6483cfc2bbe1d6ae31b9468e10e69a5e2104f61b6"),
        new("FPS", "FPS.dll", "6561a5b862608f556d4a6497e084776273185eb6060476227c0dc2d451bff1ca"),
        new("FuFuPlugin", "FufuLauncher.UnlockerIsland.dll", "f9a92bb3d5d59a362077532f05625f0c41f737df37473eb843f8aaaf0d2f89db"),
        new("FuFuPlugin", "FufuLauncher.UnlockerIsland.dll", "455c459d07d35586f2552a0963e071d20dbc1ebd4adbe8ebf6fde9e08ccba671"),
        new("YuanShen-UnlockerLite", "YuanShen-UnlockerLite.dll", "265dabd754fd5a64e55a811cfbc4ccbc9a1a7f78b23c642978a120f5bf88d05b"),
    ];

    public static bool IsBuiltIn(string folderName, string dllFileName)
    {
        return (string.Equals(folderName, PluginCatalog.MainFolderName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(dllFileName, PluginCatalog.MainDllName, StringComparison.OrdinalIgnoreCase))
            || (string.Equals(folderName, PluginCatalog.LightweightFolderName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(dllFileName, PluginCatalog.LightweightDllName, StringComparison.OrdinalIgnoreCase));
    }

    public static bool Matches(string folderName, string dllFileName, string? sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256))
        {
            return false;
        }
        foreach (DefaultTrustedEntry entry in Entries)
        {
            if (string.Equals(entry.FolderName, folderName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.DllFileName, dllFileName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.Sha256, sha256, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}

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

    public static PluginTrustCheck Check(string rootPath, InstalledPlugin plugin, PluginTrustManifest? manifest, PluginTrustOverrideManifest? overrides = null)
    {
        try
        {
            string root = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string directory = Path.GetFullPath(plugin.DirectoryPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.Equals(Path.GetDirectoryName(directory), root, StringComparison.OrdinalIgnoreCase))
            {
                return new PluginTrustCheck(false, "插件目录不在当前插件根目录的直接子目录中。");
            }
        }
        catch (Exception ex)
        {
            return new PluginTrustCheck(false, $"插件路径无效：{ex.Message}");
        }
        return CheckHash(rootPath, plugin.FolderName, plugin.DeclaredFileName, plugin.Sha256, manifest, overrides, plugin.DisplayName);
    }

    public static PluginTrustCheck CheckHash(string rootPath, string folderName, string dllFileName, string? sha256, PluginTrustManifest? manifest, PluginTrustOverrideManifest? overrides = null, string? displayName = null)
    {
        string root;
        string manifestRoot = string.Empty;
        try
        {
            root = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (manifest is not null)
            {
                manifestRoot = Path.GetFullPath(manifest.PluginRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }
        catch (Exception ex)
        {
            return new PluginTrustCheck(false, $"插件路径无效：{ex.Message}");
        }
        if (string.IsNullOrWhiteSpace(sha256))
        {
            return new PluginTrustCheck(false, "无法计算插件哈希。");
        }
        string label = string.IsNullOrWhiteSpace(displayName) ? folderName : displayName;
        string sealedError = manifest is null
            ? "缺少可信插件清单，请重新运行深渊安装器封存当前插件版本。"
            : !string.Equals(root, manifestRoot, StringComparison.OrdinalIgnoreCase)
                ? "可信清单不是为当前插件目录封存的，请重新运行深渊安装器。"
                : EvaluateSealed(manifest, folderName, dllFileName, sha256, out bool missing)
                    ? null!
                    : missing
                        ? $"插件“{label}”的当前版本未受信任，请重新运行深渊安装器或在插件设置中开启“信任此插件”。"
                        : $"插件“{label}”的 DLL 哈希与可信清单不一致，可能是未知版本或被替换。";
        bool builtIn = PluginTrustDefaults.IsBuiltIn(folderName, dllFileName);
        bool defaultMatch = PluginTrustDefaults.Matches(folderName, dllFileName, sha256);
        if (builtIn && sealedError is null)
        {
            return new PluginTrustCheck(true) { Source = PluginTrustSource.SealedManifest, IsManifestTrusted = true };
        }
        if (builtIn && defaultMatch)
        {
            return new PluginTrustCheck(true) { Source = PluginTrustSource.DefaultTrusted, IsDefaultTrusted = true };
        }
        if (builtIn)
        {
            return new PluginTrustCheck(false, $"内置插件“{label}”的 DLL 哈希与内置信任名单不一致，可能是未知版本或被替换。");
        }
        if (TryEvaluateRevoked(root, folderName, dllFileName, sha256, overrides))
        {
            return new PluginTrustCheck(false, $"插件“{label}”的信任已关闭，请在插件设置中重新开启“信任此插件”。");
        }
        if (sealedError is null)
        {
            return new PluginTrustCheck(true) { Source = PluginTrustSource.SealedManifest, IsManifestTrusted = true };
        }
        if (defaultMatch)
        {
            return new PluginTrustCheck(true) { Source = PluginTrustSource.DefaultTrusted, IsDefaultTrusted = true };
        }
        if (TryEvaluateOverride(root, folderName, dllFileName, sha256, overrides, out bool staleOverride))
        {
            return new PluginTrustCheck(true) { Source = PluginTrustSource.UserOverride, IsUserTrusted = true };
        }
        if (staleOverride)
        {
            sealedError = $"插件“{label}”的 DLL 已变化，之前的信任不再适用，请在插件设置中重新开启“信任此插件”。";
        }
        return new PluginTrustCheck(false, sealedError);
    }

    private static bool EvaluateSealed(PluginTrustManifest manifest, string folderName, string dllFileName, string sha256, out bool missing)
    {
        TrustedPluginEntry? entry = manifest.Plugins.FirstOrDefault(x =>
            string.Equals(x.FolderName, folderName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.DllFileName, dllFileName, StringComparison.OrdinalIgnoreCase));
        missing = entry is null || entry.Sha256.Length != 64;
        return !missing && MatchesHash(entry!.Sha256, sha256);
    }

    private static bool TryEvaluateOverride(string root, string folderName, string dllFileName, string sha256, PluginTrustOverrideManifest? overrides, out bool staleOverride)
    {
        staleOverride = false;
        if (overrides is null || overrides.SchemaVersion != PluginTrustOverrideStore.CurrentSchemaVersion || overrides.Plugins.Count == 0)
        {
            return false;
        }
        string overrideRoot;
        try
        {
            overrideRoot = PluginTrustOverrideStore.NormalizeRoot(overrides.PluginRoot);
        }
        catch (Exception)
        {
            return false;
        }
        if (!string.Equals(root, overrideRoot, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        UserTrustedPluginEntry? entry = overrides.Plugins.FirstOrDefault(x =>
            string.Equals(x.FolderName, folderName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.DllFileName, dllFileName, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            return false;
        }
        if (!MatchesHash(entry.Sha256, sha256))
        {
            staleOverride = true;
            return false;
        }
        return true;
    }

    private static bool TryEvaluateRevoked(string root, string folderName, string dllFileName, string sha256, PluginTrustOverrideManifest? overrides)
    {
        if (overrides is null || overrides.SchemaVersion != PluginTrustOverrideStore.CurrentSchemaVersion || overrides.RevokedPlugins.Count == 0)
        {
            return false;
        }
        string overrideRoot;
        try
        {
            overrideRoot = PluginTrustOverrideStore.NormalizeRoot(overrides.PluginRoot);
        }
        catch (Exception)
        {
            return false;
        }
        if (!string.Equals(root, overrideRoot, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        UserRevokedPluginEntry? entry = overrides.RevokedPlugins.FirstOrDefault(x =>
            string.Equals(x.FolderName, folderName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.DllFileName, dllFileName, StringComparison.OrdinalIgnoreCase));
        return entry is not null && MatchesHash(entry.Sha256, sha256);
    }

    private static bool MatchesHash(string expected, string actual)
    {
        if (expected.Length != 64 || actual.Length != 64)
        {
            return false;
        }
        try
        {
            byte[] left = Encoding.ASCII.GetBytes(expected.ToLowerInvariant());
            byte[] right = Encoding.ASCII.GetBytes(actual.ToLowerInvariant());
            return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
