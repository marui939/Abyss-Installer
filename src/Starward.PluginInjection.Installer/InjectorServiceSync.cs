using System.ComponentModel;
using System.Diagnostics;
using Starward.PluginInjection.Installer.Abyss;

namespace Starward.PluginInjection.Installer;

internal static class InjectorServiceSync
{
    public static int RunServiceSync()
    {
        try
        {
            AbyssServiceDeployment.EnsureInstalled();
            return InstallerApplication.ExitSuccess;
        }
        catch (Exception)
        {
            return InstallerApplication.ExitInstallFailed;
        }
    }

    public static async Task HandleUpdatedStartupAsync(InstallerForm form)
    {
        bool entered = false;
        try
        {
            if (!AbyssServiceDeployment.NeedsRefresh())
            {
                return;
            }
            Action retry = () => _ = HandleUpdatedStartupAsync(form);
            form.SetUpdateStatus("注入组件仍为旧版", retry);
            DialogResult answer = MessageBox.Show(
                form,
                "安装器本体已更新，但已部署的后台注入组件仍是旧版本。\n\n是否立即同步注入组件？同步过程会复用受保护的备份与回滚流程；如果取消或失败，旧组件仍然可用，安装器本体保持新版。",
                "同步注入组件",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (answer != DialogResult.Yes || !form.TryBeginBackgroundOperation())
            {
                return;
            }
            entered = true;
            form.SetUpdateStatus("正在同步注入组件…", null);
            ServiceSyncResult result = await Task.Run(SyncService);
            if (form.IsDisposed)
            {
                return;
            }
            if (result.Success)
            {
                form.SetUpdateStatus("安装器与注入组件已更新", null);
                MessageBox.Show(form, "注入组件已同步到当前安装器版本。", "同步注入组件", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                form.SetUpdateStatus("注入组件仍为旧版，点击重试", retry);
                MessageBox.Show(form, $"注入组件同步未完成：{result.Error}\n\n旧注入组件保持不变，安装器本体仍是新版。", "同步注入组件", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            if (!form.IsDisposed)
            {
                form.SetUpdateStatus("注入组件仍为旧版，点击重试", () => _ = HandleUpdatedStartupAsync(form));
                MessageBox.Show(form, $"检查注入组件版本失败：{ex.Message}\n\n安装器本体已更新，注入组件可能仍为旧版。", "同步注入组件", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        finally
        {
            if (entered)
            {
                form.EndBackgroundOperation();
            }
        }
    }

    private static ServiceSyncResult SyncService()
    {
        try
        {
            if (InstallerApplication.IsAdministrator())
            {
                AbyssServiceDeployment.EnsureInstalled();
                return new ServiceSyncResult(true, null);
            }
            string executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定当前安装器路径。");
            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = "--sync-injector-service",
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("系统没有启动注入组件同步进程。");
            process.WaitForExit();
            return process.ExitCode == InstallerApplication.ExitSuccess
                ? new ServiceSyncResult(true, null)
                : new ServiceSyncResult(false, "同步进程返回失败。");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new ServiceSyncResult(false, "你取消了管理员权限授权。");
        }
        catch (Exception ex)
        {
            return new ServiceSyncResult(false, ex.Message);
        }
    }

    private sealed record ServiceSyncResult(bool Success, string? Error);
}
