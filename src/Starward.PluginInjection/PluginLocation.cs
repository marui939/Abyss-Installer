using System.Text.Json;

namespace Starward.PluginInjection;

public sealed class AbyssLauncherSettings
{
    public bool Enabled { get; set; } = true;

    public bool IgnoreGameVersionRestriction { get; set; }

    public string? IgnoreGameVersionRestrictionVersion { get; set; }

    public bool IgnoreGameVersionRestrictionForMain { get; set; }

    public string? PluginDirectory { get; set; }

    public bool HideFolder { get; set; }
}

public static class PluginLocation
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    public static string DefaultRootPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "Abyss");

    public static string SettingsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AbyssLauncher");

    public static string SettingsPath => Path.Combine(SettingsDirectory, "settings.json");

    public static string ResolveConfiguredRootPath()
    {
        try
        {
            string? configured = LoadSettings().PluginDirectory;
            if (!string.IsNullOrWhiteSpace(configured))
            {
                string full = Path.GetFullPath(configured.Trim());
                if (Path.IsPathFullyQualified(full))
                {
                    return NormalizeDirectory(full);
                }
            }
        }
        catch (Exception)
        {
        }
        return DefaultRootPath;
    }

    public static AbyssLauncherSettings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                AbyssLauncherSettings? loaded = JsonSerializer.Deserialize<AbyssLauncherSettings>(File.ReadAllText(SettingsPath), JsonOptions);
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        catch (Exception)
        {
        }
        return new AbyssLauncherSettings();
    }

    public static void SaveSettings(AbyssLauncherSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Directory.CreateDirectory(SettingsDirectory);
        string temp = $"{SettingsPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (FileStream stream = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)))
            {
                writer.Write(JsonSerializer.Serialize(settings, JsonOptions));
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, SettingsPath, overwrite: true);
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

    public static string NormalizeDirectory(string directory)
    {
        string full = Path.GetFullPath(directory.Trim().Trim('"'));
        string root = Path.GetPathRoot(full) ?? "";
        return full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }
}
