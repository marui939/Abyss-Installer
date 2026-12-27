using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using Starward.PluginInjection.Installer.Abyss;

namespace Starward.PluginInjection.Installer;

internal sealed class AbyssDetection
{
    public required StarwardInstallation Starward { get; init; }

    public required MiHoYoInstallation MiHoYo { get; init; }

    public LauncherInjectionState StarwardInjection { get; set; } = LauncherInjectionState.Unknown;

    public LauncherInjectionState MiHoYoInjection { get; set; } = LauncherInjectionState.Unknown;

    public LauncherInjectionState MiHoYoSupportedInjection { get; set; } = LauncherInjectionState.Unknown;

    public bool HasStarward => Starward.Status == StarwardInstallStatus.Found && Starward.InstallDirectory is not null;

    public bool HasMiHoYo => MiHoYo.Status == MiHoYoInstallStatus.Found && MiHoYo.InstallDirectory is not null;
}

internal sealed class AbyssInstallSummary
{
    public bool StarwardSelected { get; set; }

    public bool MiHoYoSelected { get; set; }

    public InstallResult? StarwardResult { get; set; }

    public string? StarwardError { get; set; }

    public InstallResult? PluginDeployment { get; set; }

    public StarwardUninstallResult? StarwardUninstallResult { get; set; }

    public bool MiHoYoUninstalled { get; set; }

    public bool InjectorComponentsRemoved { get; set; }

    public string? PluginError { get; set; }

    public string? HideError { get; set; }

    public bool PluginHidden { get; set; }

    public bool HideFolderRequested { get; set; }

    public string? SettingsError { get; set; }

    public MiHoYoPatchResult? MiHoYoResult { get; set; }

    public bool MiHoYoLegacyRetained { get; set; }

    public string? MiHoYoError { get; set; }

    public AbyssServiceDeployResult? ServiceResult { get; set; }

    public string? ServiceError { get; set; }

    public string? FatalError { get; set; }

    public string? LogPath { get; set; }

    public string? BackupDirectory { get; set; }

    public bool RollbackFailed { get; set; }

    public bool HasFailure => FatalError is not null || StarwardError is not null || PluginError is not null || HideError is not null || SettingsError is not null || MiHoYoError is not null || ServiceError is not null;

    public bool NeedsAttention => HasFailure || MiHoYoLegacyRetained;

    public bool AnySuccess => StarwardResult is not null || PluginDeployment is not null || (MiHoYoResult is not null && !MiHoYoLegacyRetained) || ServiceResult is not null || StarwardUninstallResult is not null || MiHoYoUninstalled || InjectorComponentsRemoved;

    public bool AnyUninstall => StarwardUninstallResult is not null || MiHoYoUninstalled;
}

internal sealed class MappedProgress : IProgress<InstallProgress>
{
    private readonly Action<int, string> _report;

    private readonly int _start;

    private readonly int _span;

    public MappedProgress(Action<int, string> report, int start, int span)
    {
        _report = report;
        _start = start;
        _span = span;
    }

    public void Report(InstallProgress value)
    {
        int percent = _start + (int)Math.Round(Math.Clamp(value.Percent, 0, 100) * _span / 100.0);
        _report(percent, value.Message);
    }
}

internal static class InstallerApplication
{
    public const int ExitSuccess = 0;

    public const int ExitNotInstalled = 2;

    public const int ExitIncompleteInstallation = 3;

    public const int ExitElevationCancelled = 4;

    public const int ExitStarwardRunning = 5;

    public const int ExitInstallFailed = 6;

    public const int ExitVersionChangeDeclined = 7;

    public const int ExitDisclaimerDeclined = 8;

    public const string StarwardTarget = "starward";

    public const string MiHoYoTarget = "mihoyo";

    public static AbyssDetection Detect()
    {
        var detection = new AbyssDetection
        {
            Starward = StarwardLocator.Locate(),
            MiHoYo = MiHoYoLauncherLocator.Locate(),
        };
        try
        {
            var assembly = typeof(Program).Assembly;
            if (detection.HasStarward)
            {
                using Stream expectedStream = assembly.GetManifestResourceStream("Starward.PluginInjection.Installer.starward.expected.manifest.json")!;
                using var reader = new StreamReader(expectedStream);
                detection.StarwardInjection = StarwardInjectionMaintenance.Inspect(detection.Starward.InstallDirectory!, PayloadPackage.ParseManifest(reader.ReadToEnd()));
            }
        }
        catch (Exception)
        {
            detection.StarwardInjection = LauncherInjectionState.Unknown;
        }
        try
        {
            if (detection.HasMiHoYo)
            {
                byte[] payload = MiHoYoPayload.LoadEmbedded(typeof(Program).Assembly);
                detection.MiHoYoInjection = MiHoYoLauncherInstaller.InspectState(detection.MiHoYo, payload);
                detection.MiHoYoSupportedInjection = MiHoYoLauncherInstaller.InspectSupportedDirectoryState(detection.MiHoYo.InstallDirectory!, payload);
            }
        }
        catch (Exception)
        {
            detection.MiHoYoInjection = LauncherInjectionState.Unknown;
            detection.MiHoYoSupportedInjection = LauncherInjectionState.Unknown;
        }
        return detection;
    }

    public static int Run(string[] args)
    {
        bool elevatedRun = args.Any(x => string.Equals(x, "--elevated-run", StringComparison.OrdinalIgnoreCase));
        bool silent = args.Any(x => string.Equals(x, "--silent", StringComparison.OrdinalIgnoreCase));
        bool updatedHandoff = args.Any(x => x.Equals("--updated", StringComparison.OrdinalIgnoreCase)) && SelfUpdateReadiness.IsHandoff(args);
        var preselected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (args.Any(x => string.Equals(x, "--target-star", StringComparison.OrdinalIgnoreCase)))
        {
            preselected.Add(StarwardTarget);
        }
        if (args.Any(x => string.Equals(x, "--target-mihoyo", StringComparison.OrdinalIgnoreCase)))
        {
            preselected.Add(MiHoYoTarget);
        }
        string pluginDirectory = PluginBundle.DefaultDestinationDirectory;
        bool hideFolder = true;
        if (args.Any(x => string.Equals(x, "--show-plugin-dir", StringComparison.OrdinalIgnoreCase)))
        {
            hideFolder = false;
        }
        if (args.Any(x => string.Equals(x, "--hide-plugin-dir", StringComparison.OrdinalIgnoreCase)))
        {
            hideFolder = true;
        }
        LauncherOperation? starActionOverride = null;
        LauncherOperation? mihoyoActionOverride = null;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--plugin-dir", StringComparison.OrdinalIgnoreCase))
            {
                pluginDirectory = args[i + 1];
            }
            else if (string.Equals(args[i], "--star-action", StringComparison.OrdinalIgnoreCase) && Enum.TryParse<LauncherOperation>(args[i + 1], true, out LauncherOperation starParsed))
            {
                starActionOverride = starParsed;
            }
            else if (string.Equals(args[i], "--mihoyo-action", StringComparison.OrdinalIgnoreCase) && Enum.TryParse<LauncherOperation>(args[i + 1], true, out LauncherOperation mihoyoParsed))
            {
                mihoyoActionOverride = mihoyoParsed;
            }
        }
        AbyssDetection detection = Detect();
        if (silent)
        {
            return RunSilent(detection, preselected, pluginDirectory, hideFolder, starActionOverride, mihoyoActionOverride);
        }
        DisclaimerStartupDecision consent = InstallerStartupPolicy.EvaluateDisclaimer(silent, elevatedRun, updatedHandoff, HasAcceptedDisclaimer());
        if (consent.SignalUpdateReadyBeforePrompt)
        {
            SelfUpdateReadiness.TrySignal(args);
        }
        if (consent.Prompt)
        {
            using var disclaimer = new DisclaimerDialog();
            if (disclaimer.ShowDialog() != DialogResult.OK || !disclaimer.Accepted)
            {
                return ExitDisclaimerDeclined;
            }
            if (!new DisclaimerConsentStore().TryAccept(DisclaimerDialog.TermsFingerprint, out string? consentError))
            {
                Trace.TraceWarning($"未能保存免责声明同意记录，下次启动将再次询问：{consentError}");
            }
        }
        using var form = new InstallerForm(detection, preselected.Count == 0 ? null : preselected, autoStart: elevatedRun, initialPluginDirectory: pluginDirectory, initialHideFolder: hideFolder, initialStarAction: starActionOverride, initialMiHoYoAction: mihoyoActionOverride);
        if (!silent)
        {
            form.Shown += async (_, _) => await SelfUpdateFlow.HandleMainFormShownAsync(form, args);
        }
        Application.Run(form);
        return form.ExitCode;
    }

    private static bool HasAcceptedDisclaimer()
    {
        return new DisclaimerConsentStore().HasAccepted(DisclaimerDialog.TermsFingerprint);
    }

    private static int RunSilent(AbyssDetection detection, HashSet<string> preselected, string pluginDirectory, bool hideFolder, LauncherOperation? starOverride = null, LauncherOperation? mihoyoOverride = null)
    {
        if (!detection.HasStarward && !detection.HasMiHoYo)
        {
            return ExitNotInstalled;
        }
        if (!IsAdministrator())
        {
            return ExitElevationCancelled;
        }
        bool star = preselected.Count == 0 ? detection.HasStarward : preselected.Contains(StarwardTarget) && detection.HasStarward;
        bool mihoyo = preselected.Count == 0 ? detection.HasMiHoYo : preselected.Contains(MiHoYoTarget) && detection.HasMiHoYo;
        if (!star && !mihoyo)
        {
            return ExitNotInstalled;
        }
        LauncherOperation starOperation = star ? starOverride ?? LauncherOperation.Install : LauncherOperation.None;
        LauncherOperation mihoyoOperation = mihoyo ? mihoyoOverride ?? LauncherOperation.Install : LauncherOperation.None;
        if (starOperation == LauncherOperation.None && mihoyoOperation == LauncherOperation.None)
        {
            return ExitNotInstalled;
        }
        AbyssInstallSummary summary = ExecutePlan(detection, starOperation, mihoyoOperation, pluginDirectory, hideFolder, (_, _) => { });
        return summary.NeedsAttention ? ExitInstallFailed : ExitSuccess;
    }

    public static AbyssInstallSummary ExecuteInstall(AbyssDetection detection, bool starward, bool mihoyo, string pluginDirectory, bool hideFolder, Action<int, string> report)
    {
        return ExecutePlan(detection, starward ? LauncherOperation.Install : LauncherOperation.None, mihoyo ? LauncherOperation.Install : LauncherOperation.None, pluginDirectory, hideFolder, report);
    }

    public static AbyssInstallSummary ExecutePlan(AbyssDetection detection, LauncherOperation starOperation, LauncherOperation mihoyoOperation, string pluginDirectory, bool hideFolder, Action<int, string> report)
    {
        var summary = new AbyssInstallSummary { StarwardSelected = starOperation != LauncherOperation.None, MiHoYoSelected = mihoyoOperation != LauncherOperation.None, HideFolderRequested = hideFolder };
        try
        {
            mihoyoOperation = InstallerActionPlanner.NormalizeMiHoYoOperation(mihoyoOperation, detection.MiHoYoInjection);
            bool starInstalls = starOperation is LauncherOperation.Install or LauncherOperation.Reinstall or LauncherOperation.Update;
            bool starUninstalls = starOperation == LauncherOperation.Uninstall;
            bool mihoyoInstalls = mihoyoOperation is LauncherOperation.Install or LauncherOperation.Reinstall or LauncherOperation.Update;
            bool mihoyoUninstalls = mihoyoOperation == LauncherOperation.Uninstall;
            if (mihoyoInstalls && detection.HasMiHoYo && !MiHoYoLauncherInstaller.IsInstallationSupported(detection.MiHoYo))
            {
                summary.MiHoYoError = $"当前米哈游启动器版本为 {detection.MiHoYo.Version ?? "未知"}，本安装器仅支持 {MiHoYoLauncherInstaller.RequiredLauncherVersion}，未修改任何启动器文件。";
                report(100, "当前米哈游启动器版本不受支持。");
                return summary;
            }
            var assembly = typeof(Program).Assembly;
            PayloadPackage appPayload = PayloadPackage.FromEmbedded(assembly);
            PayloadPackage pluginPayload = PayloadPackage.FromResources(assembly, PluginBundle.ManifestResourceName, PluginBundle.ArchiveResourceName);
            PayloadManifest expectedManifest = LoadManifestResource(assembly, "Starward.PluginInjection.Installer.starward.expected.manifest.json", "安装器缺少 Starward 完整性清单。");
            PayloadManifest officialManifest = LoadManifestResource(assembly, "Starward.PluginInjection.Installer.starward.official.manifest.json", "安装器缺少 Starward 官方基线清单。");
            if (mihoyoInstalls || mihoyoUninstalls)
            {
                _ = MiHoYoPayload.LoadEmbedded(assembly);
            }
            if (starOperation != LauncherOperation.None && detection.HasStarward)
            {
                report(0, starUninstalls ? "正在关闭正在运行的 Starward…" : "正在关闭正在运行的 Starward 以更新组件…");
                LauncherProcessCloser.CloseStarward(detection.Starward.InstallDirectory);
            }
            if (mihoyoOperation != LauncherOperation.None && detection.HasMiHoYo)
            {
                report(0, "正在关闭正在运行的米哈游启动器…");
                LauncherProcessCloser.CloseMiHoYoLauncher(detection.MiHoYo.InstallDirectory);
            }

            if (starUninstalls)
            {
                report(5, "正在还原 Starward 官方文件并移除注入组件…");
                try
                {
                    summary.StarwardUninstallResult = StarwardInjectionMaintenance.Uninstall(detection.Starward.InstallDirectory!, appPayload.Manifest, officialManifest, expectedManifest, (percent, message) => report(5 + percent * 45 / 100, message));
                }
                catch (InstallerException ex)
                {
                    CaptureDiagnostics(summary, ex);
                    summary.StarwardError = ex.Message;
                    report(100, "Starward 注入卸载失败。");
                    return summary;
                }
            }
            else if (starInstalls)
            {
                report(1, starOperation == LauncherOperation.Update ? "正在更新 Starward 注入组件…" : "正在准备 Starward 增强组件…");
                try
                {
                    var options = new InstallOptions
                    {
                        TargetDirectory = detection.Starward.InstallDirectory!,
                        Payload = appPayload,
                        ExpectedManifest = expectedManifest,
                        AllowVersionChange = true,
                        ForceReinstall = starOperation is LauncherOperation.Reinstall or LauncherOperation.Update,
                        PluginPayload = pluginPayload,
                        PluginDirectory = pluginDirectory,
                    };
                    int span = mihoyoOperation != LauncherOperation.None ? 55 : 99;
                    summary.StarwardResult = new InstallerEngine(options).Run(new MappedProgress(report, 0, span));
                    summary.PluginDeployment = summary.StarwardResult;
                }
                catch (InstallerException ex)
                {
                    CaptureDiagnostics(summary, ex);
                    summary.StarwardError = ex.Message;
                    report(100, "Starward 安装失败，已停止后续操作。");
                    return summary;
                }
                if (!FinalizePluginLocation(summary, pluginDirectory, hideFolder, pluginPayload))
                {
                    report(100, "插件位置设置失败。");
                    return summary;
                }
                StarwardInjectionMaintenance.PreserveOriginalSnapshot(appPayload.Manifest, officialManifest);
            }

            if (mihoyoInstalls)
            {
                if (!starInstalls)
                {
                    report(1, "正在部署共享插件到所选目录…");
                    try
                    {
                        var pluginOptions = new InstallOptions
                        {
                            PluginsOnly = true,
                            Payload = appPayload,
                            PluginPayload = pluginPayload,
                            PluginDirectory = pluginDirectory,
                        };
                        summary.PluginDeployment = new InstallerEngine(pluginOptions).Run(new MappedProgress(report, 0, 28));
                    }
                    catch (InstallerException ex)
                    {
                        CaptureDiagnostics(summary, ex);
                        summary.PluginError = ex.Message;
                        report(100, "共享插件部署失败，未修改米哈游启动器。");
                        return summary;
                    }
                    if (!FinalizePluginLocation(summary, pluginDirectory, hideFolder, pluginPayload))
                    {
                        report(100, "插件位置设置失败。");
                        return summary;
                    }
                }
                if (!detection.HasMiHoYo)
                {
                    summary.MiHoYoError = "未检测到可用的米哈游启动器安装。";
                    report(100, "未检测到米哈游启动器。");
                    return summary;
                }
                byte[] miHoYoPayload = MiHoYoPayload.LoadEmbedded(assembly);
                if (mihoyoOperation is LauncherOperation.Reinstall or LauncherOperation.Update && detection.MiHoYoInjection is LauncherInjectionState.Current or LauncherInjectionState.Outdated)
                {
                    try
                    {
                        report(starInstalls ? 55 : 28, mihoyoOperation == LauncherOperation.Update ? "正在准备更新旧版注入界面…" : "正在准备重新安装注入界面…");
                        MiHoYoInjectionMaintenance.RestoreOriginal(detection.MiHoYo.InstallDirectory!, miHoYoPayload);
                    }
                    catch (InstallerException ex)
                    {
                        CaptureDiagnostics(summary, ex);
                        summary.MiHoYoError = ex.Message;
                        report(100, "无法更新或重新安装米哈游界面资源。");
                        return summary;
                    }
                }
                try
                {
                    var options = new MiHoYoInstallOptions
                    {
                        InstallDirectory = detection.MiHoYo.InstallDirectory!,
                        PatchData = miHoYoPayload,
                    };
                    int start = starInstalls ? 55 : 28;
                    int span = starInstalls ? 18 : 40;
                    summary.MiHoYoResult = new MiHoYoLauncherInstaller(options).Run(new MappedProgress(report, start, span));
                }
                catch (InstallerException ex)
                {
                    CaptureDiagnostics(summary, ex);
                    summary.MiHoYoError = ex.Message;
                    report(100, "米哈游启动器补丁安装失败。");
                    return summary;
                }
                if (summary.MiHoYoResult.Outcome == MiHoYoPatchOutcome.LegacyPatched)
                {
                    summary.MiHoYoLegacyRetained = true;
                    report(100, "检测到旧版增强界面，已保留现有注入组件。");
                    return summary;
                }
                try
                {
                    int start = starInstalls ? 74 : 69;
                    int span = starInstalls ? 25 : 30;
                    summary.ServiceResult = AbyssServiceDeployment.EnsureInstalled(new MappedProgress(report, start, span));
                }
                catch (InstallerException ex)
                {
                    string rollbackNote = "";
                    try
                    {
                        MiHoYoInjectionMaintenance.RestoreOriginal(detection.MiHoYo.InstallDirectory!, miHoYoPayload);
                        summary.MiHoYoResult = null;
                        rollbackNote = "已回滚米哈游界面资源。";
                    }
                    catch (Exception rollbackException)
                    {
                        rollbackNote = $"且界面资源回滚失败，请使用官方启动器修复：{rollbackException.Message}";
                    }
                    summary.ServiceError = $"后台注入服务部署失败：{ex.Message}；{rollbackNote}";
                    report(100, "后台注入服务部署失败。");
                    return summary;
                }
            }
            else if (mihoyoUninstalls)
            {
                byte[] miHoYoPayload = MiHoYoPayload.LoadEmbedded(assembly);
                report(starInstalls ? 55 : 30, "正在还原米哈游启动器原始界面资源…");
                try
                {
                    MiHoYoInjectionMaintenance.RestoreOriginal(detection.MiHoYo.InstallDirectory!, miHoYoPayload);
                    summary.MiHoYoUninstalled = true;
                }
                catch (InstallerException ex)
                {
                    CaptureDiagnostics(summary, ex);
                    summary.MiHoYoError = ex.Message;
                    report(100, "米哈游启动器注入卸载失败。");
                    return summary;
                }
                try
                {
                    report(90, "正在停止并移除按需注入组件…");
                    if (!AbyssServiceDeployment.RemoveInstalledComponents())
                    {
                        throw new IOException("助手可执行文件未能移除。");
                    }
                    summary.InjectorComponentsRemoved = true;
                }
                catch (Exception ex)
                {
                    summary.ServiceError = $"移除按需助手失败：{ex.Message}";
                    report(100, "卸载助手组件失败。");
                    return summary;
                }
            }

            report(100, "全部操作完成。");
            return summary;
        }
        catch (Exception ex)
        {
            summary.FatalError = $"安装器内置组件异常：{ex.Message}";
            report(100, "操作失败。");
            return summary;
        }
    }

    private static void CaptureDiagnostics(AbyssInstallSummary summary, InstallerException ex)
    {
        if (!string.IsNullOrWhiteSpace(ex.LogPath))
        {
            summary.LogPath = ex.LogPath;
        }
        if (!string.IsNullOrWhiteSpace(ex.BackupDirectory))
        {
            summary.BackupDirectory = ex.BackupDirectory;
        }
        summary.RollbackFailed |= !ex.RolledBack;
    }

    private static PayloadManifest LoadManifestResource(System.Reflection.Assembly assembly, string name, string error)
    {
        using Stream stream = assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException(error);
        using var reader = new StreamReader(stream);
        return PayloadPackage.ParseManifest(reader.ReadToEnd());
    }

    private static bool FinalizePluginLocation(AbyssInstallSummary summary, string pluginDirectory, bool hideFolder, PayloadPackage bundledPlugins)
    {
        if (summary.PluginDeployment is null)
        {
            return true;
        }
        string directory = summary.PluginDeployment.PluginDirectory ?? pluginDirectory;
        bool hiddenOk = PluginDirectoryAttributes.Apply(directory, hideFolder, out string? hideError);
        if (!hiddenOk)
        {
            summary.HideError = hideError ?? "设置插件文件夹隐藏属性失败。";
        }
        summary.PluginHidden = hiddenOk && hideFolder;
        try
        {
            AbyssLauncherSettings settings = PluginLocation.LoadSettings();
            settings.PluginDirectory = directory;
            settings.HideFolder = hiddenOk && hideFolder;
            PluginLocation.SaveSettings(settings);

            var trusted = new PluginTrustManifest { PluginRoot = Path.GetFullPath(directory) };
            var bundledHashes = bundledPlugins.Manifest.Files
                .GroupBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.First().Sha256.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase);
            foreach (InstalledPlugin plugin in PluginCatalog.Scan(directory).Plugins)
            {
                if (!plugin.IsValid || string.IsNullOrWhiteSpace(plugin.Sha256))
                {
                    continue;
                }
                string declared = plugin.DeclaredFileName;
                string stem = Path.GetFileNameWithoutExtension(declared);
                string[] candidates =
                [
                    $"{plugin.FolderName}/{declared}",
                    $"{plugin.FolderName}/{declared}.disabled",
                    $"{plugin.FolderName}/{stem}.disabled",
                ];
                string? matching = candidates.FirstOrDefault(x => bundledHashes.TryGetValue(x, out string? hash) && string.Equals(hash, plugin.Sha256, StringComparison.OrdinalIgnoreCase));
                if (matching is not null)
                {
                    trusted.Plugins.Add(new TrustedPluginEntry
                    {
                        FolderName = plugin.FolderName,
                        DllFileName = declared,
                        Sha256 = plugin.Sha256,
                        Version = plugin.Version,
                    });
                }
            }
            PluginTrust.Save(PluginTrust.DefaultManifestPath, trusted);
        }
        catch (Exception ex)
        {
            summary.SettingsError = $"保存插件位置或可信清单失败：{ex.Message}";
            return false;
        }
        return true;
    }

    public static bool IsAdministrator()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool TryElevate(LauncherOperation starOperation, LauncherOperation mihoyoOperation, string pluginDirectory, bool hideFolder, out string? error)
    {
        error = null;
        string? executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
        {
            error = "无法确定深渊安装器自身的位置。";
            return false;
        }
        var arguments = new List<string> { "--elevated-run" };
        if (starOperation != LauncherOperation.None)
        {
            arguments.Add("--target-star");
            arguments.Add("--star-action");
            arguments.Add(starOperation.ToString().ToLowerInvariant());
        }
        if (mihoyoOperation != LauncherOperation.None)
        {
            arguments.Add("--target-mihoyo");
            arguments.Add("--mihoyo-action");
            arguments.Add(mihoyoOperation.ToString().ToLowerInvariant());
        }
        arguments.Add("--plugin-dir");
        arguments.Add(QuoteArgument(pluginDirectory));
        if (hideFolder)
        {
            arguments.Add("--hide-plugin-dir");
        }
        else
        {
            arguments.Add("--show-plugin-dir");
        }
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            Arguments = string.Join(' ', arguments),
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory,
        };
        try
        {
            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                error = "系统没有启动管理员安装进程。";
                return false;
            }
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            error = "你取消了管理员权限授权，无法写入启动器安装目录。";
            return false;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            error = $"无法以管理员权限启动安装程序：{ex.Message}";
            return false;
        }
    }

    private static string QuoteArgument(string value)
    {
        if (value.Length > 0 && !value.Any(char.IsWhiteSpace) && !value.Contains('"'))
        {
            return value;
        }
        var builder = new StringBuilder();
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
}
