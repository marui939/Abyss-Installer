namespace Starward.PluginInjection.Installer.Abyss;

internal sealed class AbyssInjectionAttempt
{
    public DateTimeOffset Time { get; set; }

    public int ProcessId { get; set; }

    public string ProcessName { get; set; } = "";

    public bool Success { get; set; }

    public string? Error { get; set; }

    public string? FailedDll { get; set; }

    public int Win32Error { get; set; }

    public List<string> LoadedDlls { get; set; } = [];

    public List<string> DllHashes { get; set; } = [];
}
