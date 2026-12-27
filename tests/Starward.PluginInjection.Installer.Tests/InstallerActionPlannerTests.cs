namespace Starward.PluginInjection.Installer.Tests;

public sealed class InstallerActionPlannerTests
{
    [Theory]
    [InlineData(LauncherOperation.Install, LauncherInjectionState.Outdated, LauncherOperation.Update)]
    [InlineData(LauncherOperation.Install, LauncherInjectionState.Current, LauncherOperation.Install)]
    [InlineData(LauncherOperation.Install, LauncherInjectionState.NotInjected, LauncherOperation.Install)]
    [InlineData(LauncherOperation.Install, LauncherInjectionState.Unknown, LauncherOperation.Install)]
    [InlineData(LauncherOperation.Uninstall, LauncherInjectionState.Outdated, LauncherOperation.Uninstall)]
    [InlineData(LauncherOperation.None, LauncherInjectionState.Outdated, LauncherOperation.None)]
    public void Install_request_on_supported_outdated_injection_is_normalized_to_update(LauncherOperation requested, LauncherInjectionState detected, LauncherOperation expected)
    {
        Assert.Equal(expected, InstallerActionPlanner.NormalizeMiHoYoOperation(requested, detected));
    }

    [Fact]
    public void Primary_action_text_names_every_mixed_operation_family()
    {
        Assert.Equal("开始安装", InstallerActionPlanner.GetPrimaryActionText([LauncherOperation.Install, LauncherOperation.None]));
        Assert.Equal("一键卸载", InstallerActionPlanner.GetPrimaryActionText([LauncherOperation.Uninstall, LauncherOperation.Uninstall]));
        Assert.Equal("更新注入", InstallerActionPlanner.GetPrimaryActionText([LauncherOperation.Update]));
        Assert.Equal("执行安装与卸载", InstallerActionPlanner.GetPrimaryActionText([LauncherOperation.Install, LauncherOperation.Uninstall]));
        Assert.Equal("执行更新与卸载", InstallerActionPlanner.GetPrimaryActionText([LauncherOperation.Update, LauncherOperation.Uninstall]));
        Assert.Equal("执行安装与更新", InstallerActionPlanner.GetPrimaryActionText([LauncherOperation.Install, LauncherOperation.Update]));
    }

    [Fact]
    public void Mixed_action_confirmation_is_required_when_any_uninstall_is_combined()
    {
        Assert.False(InstallerActionPlanner.RequiresMixedActionConfirmation([LauncherOperation.Install]));
        Assert.False(InstallerActionPlanner.RequiresMixedActionConfirmation([LauncherOperation.Install, LauncherOperation.Install]));
        Assert.False(InstallerActionPlanner.RequiresMixedActionConfirmation([LauncherOperation.Install, LauncherOperation.Update]));
        Assert.True(InstallerActionPlanner.RequiresMixedActionConfirmation([LauncherOperation.Install, LauncherOperation.Uninstall]));
        Assert.True(InstallerActionPlanner.RequiresMixedActionConfirmation([LauncherOperation.None, LauncherOperation.Uninstall, LauncherOperation.Update]));
    }
}
