namespace Starward.PluginInjection;

public enum PluginOptionKind
{
    Boolean,
    Integer,
    Float,
    String,
    Key,
    Unsupported,
}

public sealed record PluginOption(string Section, string Key, string DisplayName, PluginOptionKind Kind, string Value, string? Help = null);

public sealed record PluginOptionUpdate(string Section, string Key, string Value);

public sealed class InstalledPlugin
{
    public string FolderName { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string? Developer { get; init; }
    public string? Version { get; init; }
    public string? GameVersion { get; init; }
    public string DirectoryPath { get; init; } = string.Empty;
    public string ConfigPath { get; init; } = string.Empty;
    public string DeclaredFileName { get; init; } = string.Empty;
    public string? ActiveDllPath { get; init; }
    public string? DisabledDllPath { get; init; }
    public bool IsMain { get; init; }
    public bool IsEnabled { get; init; }
    public bool IsValid { get; init; }
    public bool IsTrusted { get; set; }
    public bool IsManifestTrusted { get; set; }
    public bool IsUserTrusted { get; set; }
    public bool IsDefaultTrusted { get; set; }
    public PluginTrustSource TrustSource { get; set; }
    public bool CanToggleTrust => IsValid;
    public string? Sha256 { get; init; }
    public string? Error { get; init; }
    public string? TrustError { get; set; }
    public IReadOnlyList<PluginOption> Options { get; init; } = [];
}

public sealed record PluginLoadEntry(string FolderName, string DisplayName, string DllPath, string Sha256);

public sealed class PluginCatalogResult
{
    public required string RootPath { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<InstalledPlugin> Plugins { get; init; } = [];

    public InstalledPlugin? MainPlugin => Plugins.FirstOrDefault(x => x.IsMain);
    public bool IsUsable => Error is null && MainPlugin is { IsEnabled: true, IsValid: true };
}

public sealed class PluginLaunchPlan
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<string> DllPaths { get; init; } = [];
    public IReadOnlyList<PluginLoadEntry> Entries { get; init; } = [];
}

public sealed class PluginInjectionJob
{
    public required string GameExecutablePath { get; init; }
    public required string Arguments { get; init; }
    public required string WorkingDirectory { get; init; }
    public required List<string> DllPaths { get; init; }
    public required string ResultPath { get; init; }
    public string? PluginRootPath { get; init; }
}

public sealed record PluginOperationResult(bool Success, string? Error = null);

public sealed class PluginInjectionResult
{
    public bool Success { get; init; }
    public int ProcessId { get; init; }
    public string? FailedDll { get; init; }
    public int Win32Error { get; init; }
    public string? Error { get; init; }
}
