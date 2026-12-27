namespace Starward.PluginInjection.Installer;

public static class InstallerActionPlanner
{
    public static LauncherOperation NormalizeMiHoYoOperation(LauncherOperation requested, LauncherInjectionState detectedInjection)
    {
        return requested == LauncherOperation.Install && detectedInjection == LauncherInjectionState.Outdated
            ? LauncherOperation.Update
            : requested;
    }

    public static string GetPrimaryActionText(IEnumerable<LauncherOperation> operations)
    {
        LauncherOperation[] selected = operations.Where(x => x != LauncherOperation.None).Distinct().ToArray();
        if (selected.Length == 0)
        {
            return "开始安装";
        }
        if (selected.Length == 1)
        {
            return selected[0] switch
            {
                LauncherOperation.Uninstall => "一键卸载",
                LauncherOperation.Update => "更新注入",
                LauncherOperation.Reinstall => "重新安装注入",
                _ => "开始安装",
            };
        }
        if (selected.Contains(LauncherOperation.Uninstall))
        {
            return "执行" + string.Join("与", selected.Where(x => x != LauncherOperation.Uninstall).Select(DescribeOperation).Append("卸载"));
        }
        return "执行" + string.Join("与", selected.Select(DescribeOperation));
    }

    public static bool RequiresMixedActionConfirmation(IEnumerable<LauncherOperation> operations)
    {
        LauncherOperation[] selected = operations.Where(x => x != LauncherOperation.None).Distinct().ToArray();
        return selected.Length > 1 && selected.Contains(LauncherOperation.Uninstall);
    }

    public static string DescribeOperation(LauncherOperation operation)
    {
        return operation switch
        {
            LauncherOperation.Install => "安装",
            LauncherOperation.Update => "更新",
            LauncherOperation.Reinstall => "重新安装",
            LauncherOperation.Uninstall => "卸载",
            _ => "无操作",
        };
    }
}
