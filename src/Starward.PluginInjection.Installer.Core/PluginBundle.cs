namespace Starward.PluginInjection.Installer;

public static class PluginBundle
{
    public const string ManifestResourceName = "Starward.PluginInjection.Installer.plugins.manifest.json";

    public const string ArchiveResourceName = "Starward.PluginInjection.Installer.plugins.zip";

    public static string DefaultDestinationDirectory => PluginLocation.ResolveConfiguredRootPath();

    public static string GetDisplayName(string folderName)
    {
        return folderName switch
        {
            "FuFuPlugin" => "FufuLauncher 主插件",
            "Autopickup" => "自动拾取",
            "Drop" => "Drop-Plugin",
            "FPS" => "帧数显示",
            "SkillCdDisplayPlugin" => "显示全队技能CD",
            _ => folderName,
        };
    }
}
