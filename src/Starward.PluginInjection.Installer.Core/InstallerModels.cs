namespace Starward.PluginInjection.Installer;

public enum LauncherInjectionState
{
    Unknown,
    NotInjected,
    Current,
    Outdated,
}

public enum InstallOutcome
{
    Installed,
    AlreadyInstalled,
}

public enum InstallStage
{
    Checking,
    Extracting,
    BackingUp,
    Applying,
    Verifying,
    Completed,
}

public enum InstallFailureKind
{
    NotInstalled,
    IncompleteInstallation,
    StarwardRunning,
    VersionMismatch,
    AccessDenied,
    PayloadInvalid,
    ExtractionFailed,
    BackupFailed,
    CopyFailed,
    VerificationFailed,
    PluginInstallFailed,
    MiHoYoUnsupportedVersion,
    MiHoYoRunning,
    MiHoYoPatchFailed,
    InjectorServiceFailed,
    IncompatibleBase,
    RollbackFailed,
    Unknown,
}

public sealed record InstallProgress(InstallStage Stage, int Percent, string Message);

public sealed class InstallOptions
{
    public string? TargetDirectory { get; init; }

    public bool PluginsOnly { get; init; }

    public required PayloadPackage Payload { get; init; }

    /// <summary>完整的目标文件清单；为空时表示 Payload 本身包含全部文件。</summary>
    public PayloadManifest? ExpectedManifest { get; init; }

    public string? WorkRoot { get; init; }

    public bool AllowVersionChange { get; init; }

    public bool ForceReinstall { get; init; }

    public Func<bool>? IsStarwardRunning { get; init; }

    public PayloadPackage? PluginPayload { get; init; }

    public string? PluginDirectory { get; init; }
}

public sealed class InstallResult
{
    public required InstallOutcome Outcome { get; init; }

    public required string TargetDirectory { get; init; }

    public string PreviousVersion { get; init; } = "";

    public required string InstalledVersion { get; init; }

    public int ChangedFiles { get; init; }

    public int AddedFiles { get; init; }

    public string? BackupDirectory { get; init; }

    public string? LogPath { get; init; }

    public string? PluginDirectory { get; init; }

    public int AddedPluginFiles { get; init; }

    public IReadOnlyList<string> InstalledPlugins { get; init; } = [];

    public IReadOnlyList<string> PreservedPlugins { get; init; } = [];

    public TimeSpan Elapsed { get; init; }
}

public sealed class InstallerException : Exception
{
    public InstallerException(InstallFailureKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    public InstallFailureKind Kind { get; }

    /// <summary>True when the target directory is known to be back in its pre-install state.</summary>
    public bool RolledBack { get; internal set; } = true;

    public string? LogPath { get; internal set; }

    public string? BackupDirectory { get; internal set; }
}
