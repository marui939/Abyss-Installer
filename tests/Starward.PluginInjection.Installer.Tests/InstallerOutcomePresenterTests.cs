namespace Starward.PluginInjection.Installer.Tests;

public sealed class InstallerOutcomePresenterTests
{
    [Theory]
    [InlineData(LauncherOperation.Install, "安装成功")]
    [InlineData(LauncherOperation.Update, "更新成功")]
    [InlineData(LauncherOperation.Reinstall, "重新安装成功")]
    [InlineData(LauncherOperation.Uninstall, "卸载成功")]
    public void Headline_matches_single_operation(LauncherOperation operation, string expectedTitle)
    {
        InstallerResultHeadline headline = InstallerOutcomePresenter.BuildHeadline(new InstallerOutcomeContext(operation, LauncherOperation.None, false, true, false));

        Assert.Equal(InstallerResultTone.Success, headline.Tone);
        Assert.Equal(expectedTitle, headline.Title);
        Assert.False(headline.OfferRetry);
    }

    [Fact]
    public void Mixed_operations_use_neutral_success_headline()
    {
        InstallerResultHeadline headline = InstallerOutcomePresenter.BuildHeadline(new InstallerOutcomeContext(LauncherOperation.Update, LauncherOperation.Uninstall, false, true, false));

        Assert.Equal("操作成功", headline.Title);
        Assert.Equal("所选操作已完成。", headline.Subtitle);
    }

    [Fact]
    public void Legacy_mihoyo_result_is_incomplete_warning_with_retry()
    {
        InstallerResultHeadline headline = InstallerOutcomePresenter.BuildHeadline(new InstallerOutcomeContext(LauncherOperation.Install, LauncherOperation.Install, false, false, true));

        Assert.Equal(InstallerResultTone.Warning, headline.Tone);
        Assert.Equal("操作未完全完成", headline.Title);
        Assert.Contains("新版注入与助手未部署", headline.Subtitle);
        Assert.True(headline.OfferRetry);
    }

    [Fact]
    public void Starward_success_does_not_hide_mihoyo_legacy_warning()
    {
        InstallerResultHeadline headline = InstallerOutcomePresenter.BuildHeadline(new InstallerOutcomeContext(LauncherOperation.Install, LauncherOperation.Update, false, true, true));

        Assert.Equal(InstallerResultTone.Warning, headline.Tone);
        Assert.Equal("操作未完全完成", headline.Title);
        Assert.True(headline.OfferRetry);
    }

    [Theory]
    [InlineData(true, InstallerResultTone.Warning, "操作完成，但部分步骤失败")]
    [InlineData(false, InstallerResultTone.Error, "操作失败")]
    public void Technical_failures_keep_their_existing_severity(bool hasSuccess, InstallerResultTone expectedTone, string expectedTitle)
    {
        InstallerResultHeadline headline = InstallerOutcomePresenter.BuildHeadline(new InstallerOutcomeContext(LauncherOperation.Install, LauncherOperation.Install, true, hasSuccess, false));

        Assert.Equal(expectedTone, headline.Tone);
        Assert.Equal(expectedTitle, headline.Title);
        Assert.True(headline.OfferRetry);
    }

    [Fact]
    public void Starward_success_copy_distinguishes_install_update_reinstall()
    {
        Assert.Equal("插件注入功能已安装到 C:\\Program Files\\Starward", InstallerOutcomePresenter.StarwardDetail(LauncherOperation.Install, InstallOutcome.Installed, "C:\\Program Files\\Starward", "0.19.6"));
        Assert.Equal("插件注入功能已更新到 0.19.6", InstallerOutcomePresenter.StarwardDetail(LauncherOperation.Update, InstallOutcome.Installed, "C:\\Program Files\\Starward", "0.19.6"));
        Assert.Equal("插件注入功能已重新安装到 C:\\Program Files\\Starward", InstallerOutcomePresenter.StarwardDetail(LauncherOperation.Reinstall, InstallOutcome.Installed, "C:\\Program Files\\Starward", "0.19.6"));
        Assert.Equal("插件注入功能已是最新版本。", InstallerOutcomePresenter.StarwardDetail(LauncherOperation.Update, InstallOutcome.AlreadyInstalled, "C:\\Program Files\\Starward", "0.19.6"));
    }

    [Fact]
    public void Mihoyo_copy_distinguishes_actions_and_legacy_is_warning()
    {
        Assert.Equal("米哈游启动器的插件注入界面已更新。", InstallerOutcomePresenter.MiHoYoDetail(LauncherOperation.Update, MiHoYoPatchOutcome.Installed));
        Assert.Equal("米哈游启动器的插件注入界面已重新安装。", InstallerOutcomePresenter.MiHoYoDetail(LauncherOperation.Reinstall, MiHoYoPatchOutcome.Installed));
        Assert.Equal("米哈游启动器的插件注入界面已写入。", InstallerOutcomePresenter.MiHoYoDetail(LauncherOperation.Install, MiHoYoPatchOutcome.Installed));
        Assert.Equal(InstallerResultRowTone.Success, InstallerOutcomePresenter.MiHoYoRowTone(MiHoYoPatchOutcome.Installed));
        Assert.Equal(InstallerResultRowTone.Success, InstallerOutcomePresenter.MiHoYoRowTone(MiHoYoPatchOutcome.AlreadyPatched));
        Assert.Equal(InstallerResultRowTone.Warning, InstallerOutcomePresenter.MiHoYoRowTone(MiHoYoPatchOutcome.LegacyPatched));

        string legacy = InstallerOutcomePresenter.MiHoYoDetail(LauncherOperation.Install, MiHoYoPatchOutcome.LegacyPatched);
        Assert.Contains("官方启动器恢复原版", legacy);
        Assert.Contains("再重试", legacy);
    }

    [Fact]
    public void Shared_plugin_copy_is_compact_and_confirms_hidden_state_in_title()
    {
        Assert.Equal("共享插件", InstallerOutcomePresenter.SharedPluginsTitle(false));
        Assert.Equal("共享插件（已隐藏）", InstallerOutcomePresenter.SharedPluginsTitle(true));
        Assert.Equal("原有 5 个插件及配置已保留于 C:\\Plugins", InstallerOutcomePresenter.SharedPluginsDetail(0, 5, "C:\\Plugins"));
        Assert.Equal("已安装 3 个内置插件到 C:\\Plugins", InstallerOutcomePresenter.SharedPluginsDetail(3, 0, "C:\\Plugins"));
        Assert.Equal("已安装 3 个内置插件到 C:\\Plugins，原有 2 个插件及配置已保留", InstallerOutcomePresenter.SharedPluginsDetail(3, 2, "C:\\Plugins"));
        Assert.Equal("共享插件已就位：C:\\Plugins", InstallerOutcomePresenter.SharedPluginsDetail(0, 0, "C:\\Plugins"));
    }
}
