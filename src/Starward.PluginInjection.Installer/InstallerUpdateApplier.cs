using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;

namespace Starward.PluginInjection.Installer;

internal static class InstallerUpdateApplier
{
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromMinutes(10);

    public static int Run(string[] args)
    {
        string? target = null;
        string? expectedHash = null;
        int waitPid = 0;
        bool elevationRetried = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (i + 1 < args.Length && args[i].Equals("--target", StringComparison.OrdinalIgnoreCase)) target = args[++i];
            else if (i + 1 < args.Length && args[i].Equals("--wait-pid", StringComparison.OrdinalIgnoreCase)) int.TryParse(args[++i], out waitPid);
            else if (i + 1 < args.Length && args[i].Equals("--sha256", StringComparison.OrdinalIgnoreCase)) expectedHash = args[++i];
            else if (args[i].Equals("--elevation-retried", StringComparison.OrdinalIgnoreCase)) elevationRetried = true;
        }
        string? targetFull = null;
        string? self = null;
        bool oldMayStillRun = false;
        InstallerUpdateTransaction? transaction = null;
        try
        {
            if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(expectedHash) || expectedHash.Length != 64 || !expectedHash.All(Uri.IsHexDigit))
            {
                return 2;
            }
            targetFull = Path.GetFullPath(target);
            if (!targetFull.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(targetFull))
            {
                return 3;
            }
            self = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定更新程序自身位置。");
            self = Path.GetFullPath(self);
            if (!InstallerUpdateTransaction.ComputeSha256(self).Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("更新程序自校验失败。");
            }
            if (waitPid > 0)
            {
                using Process? old = FindOldInstaller(waitPid, targetFull);
                if (old is not null && !old.WaitForExit(30000))
                {
                    oldMayStillRun = true;
                    throw new TimeoutException("原安装器仍在运行，未修改任何安装器文件。");
                }
            }
            transaction = new InstallerUpdateTransaction(self, targetFull, expectedHash);
            try
            {
                transaction.Prepare();
                transaction.Commit();
                transaction.VerifyCommitted();
            }
            catch (UnauthorizedAccessException) when (!transaction.Committed && !elevationRetried && !IsAdministrator())
            {
                transaction.CleanupStaging();
                return RelaunchElevated(self, targetFull, waitPid, expectedHash);
            }
            if (string.IsNullOrWhiteSpace(Path.GetDirectoryName(self)))
            {
                throw new InvalidOperationException("无法确定更新程序目录。");
            }
            LaunchAndConfirmNewVersion(targetFull, self);
            transaction.CleanupOlderBackups();
            new SelfUpdateStorage().TryDeleteUpdateDirectory(Path.GetDirectoryName(self));
            return 0;
        }
        catch (Exception ex)
        {
            bool restored = false;
            bool oldRestarted = false;
            string note;
            try
            {
                if (transaction is { Committed: true })
                {
                    if (transaction.TryRollback(out string? rollbackError))
                    {
                        restored = true;
                        if (!oldMayStillRun)
                        {
                            oldRestarted = TryLaunchOld(targetFull);
                        }
                        note = oldRestarted
                            ? "已恢复上一版本并重新打开旧版安装器。"
                            : "已恢复上一版本，但未能自动打开，请手动运行安装器。";
                    }
                    else
                    {
                        note = $"恢复旧版本失败：{rollbackError}\n已保留旧版本备份：{transaction.BackupPath}";
                    }
                }
                else
                {
                    transaction?.CleanupStaging();
                    if (oldMayStillRun)
                    {
                        note = "原安装器仍在运行，未修改安装器文件。请关闭旧窗口后重试。";
                    }
                    else
                    {
                        oldRestarted = TryLaunchOld(targetFull);
                        note = oldRestarted
                            ? "当前版本未被修改，已重新打开旧版安装器。"
                            : "当前版本未被修改，请手动运行安装器。";
                    }
                }
            }
            catch (Exception rollbackException)
            {
                note = $"处理更新失败状态时发生异常：{rollbackException.Message}";
            }
            if (!string.IsNullOrEmpty(self) && !(restored && oldRestarted))
            {
                new SelfUpdateStorage().TryDeleteUpdateDirectory(Path.GetDirectoryName(self));
            }
            try
            {
                MessageBox.Show($"自动更新失败：{ex.Message}\n\n{note}", "深渊安装器更新", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch (Exception)
            {
            }
            return 1;
        }
    }

    private static Process? FindOldInstaller(int pid, string targetPath)
    {
        try
        {
            Process process = Process.GetProcessById(pid);
            try
            {
                string? path = process.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(path) && !Path.GetFullPath(path).Equals(targetPath, StringComparison.OrdinalIgnoreCase))
                {
                    process.Dispose();
                    return null;
                }
            }
            catch (Exception)
            {
            }
            return process;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool IsAdministrator()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static int RelaunchElevated(string selfPath, string targetFull, int waitPid, string expectedHash)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = selfPath,
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(selfPath),
                Arguments = $"--apply-update --target {QuoteArgument(targetFull)} --wait-pid {waitPid} --sha256 {expectedHash} --elevation-retried",
            };
            using Process? elevated = Process.Start(startInfo);
            if (elevated is null)
            {
                throw new InvalidOperationException("系统没有启动提权后的更新程序。");
            }
            elevated.WaitForExit();
            return elevated.ExitCode;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            MessageBox.Show("已取消管理员权限授权，当前安装器未被修改。", "深渊安装器更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }
        catch (Exception ex)
        {
            try
            {
                MessageBox.Show($"无法以管理员权限重试更新：{ex.Message}\n\n当前安装器未被修改。", "深渊安装器更新", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch (Exception)
            {
            }
            return 1;
        }
    }

    private static string QuoteArgument(string value)
    {
        if (value.Length > 0 && !value.Any(char.IsWhiteSpace) && !value.Contains('"'))
        {
            return value;
        }
        var builder = new System.Text.StringBuilder();
        builder.Append('"');
        int backslashes = 0;
        foreach (char c in value)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                builder.Append('\\', backslashes * 2 + 1);
                builder.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    builder.Append('\\', backslashes);
                    backslashes = 0;
                }
                builder.Append(c);
            }
        }
        if (backslashes > 0)
        {
            builder.Append('\\', backslashes * 2);
        }
        builder.Append('"');
        return builder.ToString();
    }

    private static void LaunchAndConfirmNewVersion(string targetFull, string updaterPath)
    {
        string directory = Path.GetDirectoryName(targetFull) ?? throw new InvalidOperationException("目标目录无效。");
        string token = Guid.NewGuid().ToString("N");
        string updaterDirectory = Path.GetDirectoryName(updaterPath) ?? throw new InvalidOperationException("无法确定更新程序目录。");
        string readyFile = Path.Combine(updaterDirectory, ".ready-" + token);
        var startInfo = new ProcessStartInfo
        {
            FileName = targetFull,
            UseShellExecute = false,
            WorkingDirectory = directory,
        };
        string? handoffRoot = Path.GetDirectoryName(updaterDirectory);
        if (!string.IsNullOrWhiteSpace(handoffRoot))
        {
            startInfo.Environment[SelfUpdateReadiness.RootEnvironmentVariable] = handoffRoot;
        }
        startInfo.ArgumentList.Add("--updated");
        startInfo.ArgumentList.Add("--skip-update-check");
        startInfo.ArgumentList.Add("--update-ready");
        startInfo.ArgumentList.Add(token);
        startInfo.ArgumentList.Add("--update-ready-file");
        startInfo.ArgumentList.Add(readyFile);
        using Process child = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动更新后的安装器。");
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < ReadyTimeout)
        {
            child.Refresh();
            if (child.HasExited)
            {
                throw new InvalidOperationException($"更新后的安装器在完成启动前退出，退出码：{child.ExitCode}。");
            }
            try
            {
                if (File.Exists(readyFile) && string.Equals(File.ReadAllText(readyFile).Trim(), token, StringComparison.Ordinal))
                {
                    return;
                }
            }
            catch (Exception)
            {
            }
            Thread.Sleep(100);
        }
        try
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                child.WaitForExit(5000);
            }
        }
        catch (Exception)
        {
        }
        throw new TimeoutException("更新后的安装器未在限定时间内完成启动。");
    }

    private static bool TryLaunchOld(string? targetFull)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(targetFull) || !File.Exists(targetFull))
            {
                return false;
            }
            var startInfo = new ProcessStartInfo
            {
                FileName = targetFull,
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(targetFull),
            };
            startInfo.ArgumentList.Add("--updated");
            startInfo.ArgumentList.Add("--skip-update-check");
            using Process? process = Process.Start(startInfo);
            return process is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

internal static class InstallerUpdateLauncher
{
    public static void LaunchAndExit(string downloadedExe, UpdateRelease release)
    {
        string target = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定当前安装器路径。");
        target = Path.GetFullPath(target);
        string directory = Path.GetDirectoryName(target) ?? Path.GetTempPath();
        bool elevate = !CanWriteDirectory(directory);
        var startInfo = new ProcessStartInfo
        {
            FileName = downloadedExe,
            UseShellExecute = elevate,
            WorkingDirectory = directory,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        if (elevate)
        {
            startInfo.Verb = "runas";
            startInfo.Arguments = $"--apply-update --target \"{target}\" --wait-pid {Environment.ProcessId} --sha256 {release.Sha256}";
        }
        else
        {
            startInfo.UseShellExecute = false;
            startInfo.ArgumentList.Add("--apply-update");
            startInfo.ArgumentList.Add("--target");
            startInfo.ArgumentList.Add(target);
            startInfo.ArgumentList.Add("--wait-pid");
            startInfo.ArgumentList.Add(Environment.ProcessId.ToString());
            startInfo.ArgumentList.Add("--sha256");
            startInfo.ArgumentList.Add(release.Sha256);
        }
        using Process launched = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动更新替换进程。");
    }

    private static bool CanWriteDirectory(string directory)
    {
        string probe = Path.Combine(directory, $".abyss-update-write-{Guid.NewGuid():N}.tmp");
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            try
            {
                if (File.Exists(probe))
                {
                    File.Delete(probe);
                }
            }
            catch (Exception)
            {
            }
            return false;
        }
    }
}
