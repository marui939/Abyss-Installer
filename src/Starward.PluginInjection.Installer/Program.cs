using Starward.PluginInjection.Installer.Abyss;

namespace Starward.PluginInjection.Installer;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Any(x => string.Equals(x, "--apply-update", StringComparison.OrdinalIgnoreCase)))
        {
            return InstallerUpdateApplier.Run(args);
        }
        if (args.Any(x => string.Equals(x, "--sync-injector-service", StringComparison.OrdinalIgnoreCase)))
        {
            return InjectorServiceSync.RunServiceSync();
        }
        if (args.Any(x => string.Equals(x, "--injector-service", StringComparison.OrdinalIgnoreCase)))
        {
            if (args.Any(x => string.Equals(x, "--launch-suspended", StringComparison.OrdinalIgnoreCase)))
            {
                return AbyssLaunchBroker.Run();
            }
            return AbyssInjectorService.Run();
        }
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            Application.SetDefaultFont(new Font("Microsoft YaHei UI", 9F));
        }
        catch (Exception)
        {
        }
        try
        {
            return InstallerApplication.Run(args);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"安装器发生意外错误：\n{ex.Message}", "Starward 插件注入安装器", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return InstallerApplication.ExitInstallFailed;
        }
    }
}
