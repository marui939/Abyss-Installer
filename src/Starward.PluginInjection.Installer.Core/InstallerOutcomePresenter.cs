namespace Starward.PluginInjection.Installer;

public enum LauncherOperation
{
    None,
    Install,
    Reinstall,
    Update,
    Uninstall,
}

public enum InstallerResultTone
{
    Success,
    Warning,
    Error,
}

public enum InstallerResultRowTone
{
    Success,
    Warning,
    Error,
}

public sealed record InstallerOutcomeContext(
    LauncherOperation StarAction,
    LauncherOperation MiHoYoAction,
    bool HasFailure,
    bool HasSuccess,
    bool LegacyRetained);

public sealed record InstallerResultHeadline(InstallerResultTone Tone, string Title, string Subtitle, bool OfferRetry);

public static class InstallerOutcomePresenter
{
    public static InstallerResultHeadline BuildHeadline(InstallerOutcomeContext context)
    {
        if (context.LegacyRetained)
        {
            string subtitle = context.HasFailure
                ? "部分操作失败，旧版注入组件与新版助手未完成更新。"
                : "旧版注入组件已保留，新版注入与助手未部署。";
            return new InstallerResultHeadline(InstallerResultTone.Warning, "操作未完全完成", subtitle, true);
        }
        if (context.HasFailure)
        {
            return context.HasSuccess
                ? new InstallerResultHeadline(InstallerResultTone.Warning, "操作完成，但部分步骤失败", "成功的部分已保留，可点击重试继续完成失败步骤。", true)
                : new InstallerResultHeadline(InstallerResultTone.Error, "操作失败", "未完成操作，请查看下方原因。", true);
        }

        LauncherOperation[] operations = new[] { context.StarAction, context.MiHoYoAction }
            .Where(x => x != LauncherOperation.None)
            .Distinct()
            .ToArray();
        if (operations.Length == 0)
        {
            return new InstallerResultHeadline(InstallerResultTone.Success, "操作完成", "所选操作已完成。", false);
        }
        if (operations.All(x => x == LauncherOperation.Uninstall))
        {
            return new InstallerResultHeadline(InstallerResultTone.Success, "卸载成功", "所选启动器已恢复原版运行方式，插件与个人配置保留。", false);
        }
        if (operations.All(x => x == LauncherOperation.Install))
        {
            return new InstallerResultHeadline(InstallerResultTone.Success, "安装成功", "所选启动器的插件注入功能已部署完成。", false);
        }
        if (operations.All(x => x == LauncherOperation.Update))
        {
            return new InstallerResultHeadline(InstallerResultTone.Success, "更新成功", "所选启动器的插件注入功能已更新。", false);
        }
        if (operations.All(x => x == LauncherOperation.Reinstall))
        {
            return new InstallerResultHeadline(InstallerResultTone.Success, "重新安装成功", "所选启动器的插件注入功能已重新安装。", false);
        }
        return new InstallerResultHeadline(InstallerResultTone.Success, "操作成功", "所选操作已完成。", false);
    }

    public static string StarwardDetail(LauncherOperation action, InstallOutcome outcome, string targetDirectory, string installedVersion)
    {
        if (outcome == InstallOutcome.AlreadyInstalled)
        {
            return "插件注入功能已是最新版本。";
        }
        return action switch
        {
            LauncherOperation.Update => $"插件注入功能已更新到 {installedVersion}",
            LauncherOperation.Reinstall => $"插件注入功能已重新安装到 {targetDirectory}",
            _ => $"插件注入功能已安装到 {targetDirectory}",
        };
    }

    public static string MiHoYoDetail(LauncherOperation action, MiHoYoPatchOutcome outcome)
    {
        return outcome switch
        {
            MiHoYoPatchOutcome.AlreadyPatched => "插件注入界面已是最新版本。",
            MiHoYoPatchOutcome.LegacyPatched => "旧版组件已保留；请先用官方启动器恢复原版，再重试。",
            _ => action switch
            {
                LauncherOperation.Update => "米哈游启动器的插件注入界面已更新。",
                LauncherOperation.Reinstall => "米哈游启动器的插件注入界面已重新安装。",
                _ => "米哈游启动器的插件注入界面已写入。",
            },
        };
    }

    public static InstallerResultRowTone MiHoYoRowTone(MiHoYoPatchOutcome outcome)
    {
        return outcome == MiHoYoPatchOutcome.LegacyPatched ? InstallerResultRowTone.Warning : InstallerResultRowTone.Success;
    }

    public static string SharedPluginsTitle(bool hidden)
    {
        return hidden ? "共享插件（已隐藏）" : "共享插件";
    }

    public static string SharedPluginsDetail(int installedCount, int preservedCount, string? pluginDirectory)
    {
        if (installedCount > 0)
        {
            string detail = $"已安装 {installedCount} 个内置插件到 {pluginDirectory}";
            return preservedCount > 0 ? detail + $"，原有 {preservedCount} 个插件及配置已保留" : detail;
        }
        if (preservedCount > 0)
        {
            return $"原有 {preservedCount} 个插件及配置已保留于 {pluginDirectory}";
        }
        return $"共享插件已就位：{pluginDirectory}";
    }
}
