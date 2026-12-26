using System.Runtime.InteropServices;

namespace Starward.PluginInjection;

public readonly record struct RemoteModuleCheck(bool Found, bool MatchesExpected, string? LoadedPath);

public static class RemoteModuleVerifier
{
    private const uint TH32CS_SNAPMODULE = 0x00000008;
    private const uint TH32CS_SNAPMODULE32 = 0x00000010;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    public static RemoteModuleCheck FindModule(int processId, string expectedDllPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new RemoteModuleCheck(false, false, null);
        }
        string expected = Normalize(expectedDllPath);
        string expectedName = Path.GetFileName(expected);
        IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, (uint)processId);
        if (snapshot == InvalidHandleValue || snapshot == IntPtr.Zero)
        {
            return new RemoteModuleCheck(false, false, null);
        }
        try
        {
            var entry = new MODULEENTRY32W { dwSize = (uint)Marshal.SizeOf<MODULEENTRY32W>() };
            if (!Module32FirstW(snapshot, ref entry))
            {
                return new RemoteModuleCheck(false, false, null);
            }
            do
            {
                string loaded = Normalize(entry.szExePath ?? string.Empty);
                string loadedName = string.IsNullOrEmpty(loaded) ? entry.szModule ?? string.Empty : Path.GetFileName(loaded);
                if (string.Equals(loadedName, expectedName, StringComparison.OrdinalIgnoreCase))
                {
                    return new RemoteModuleCheck(true, string.Equals(loaded, expected, StringComparison.OrdinalIgnoreCase), loaded);
                }
            }
            while (Module32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return new RemoteModuleCheck(false, false, null);
    }

    public static async Task<RemoteModuleCheck> WaitForModuleAsync(int processId, string expectedDllPath, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        RemoteModuleCheck last;
        do
        {
            last = FindModule(processId, expectedDllPath);
            if (last.Found && last.MatchesExpected)
            {
                return last;
            }
            await Task.Delay(40).ConfigureAwait(false);
        }
        while (Environment.TickCount64 < deadline);
        return last;
    }

    private static string Normalize(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            path = path[4..];
        }
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception)
        {
            return path.Trim();
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MODULEENTRY32W
    {
        public uint dwSize;
        public uint th32ModuleID;
        public uint th32ProcessID;
        public uint GlblcntUsage;
        public uint ProccntUsage;
        public IntPtr modBaseAddr;
        public uint modBaseSize;
        public IntPtr hModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExePath;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Module32FirstW(IntPtr hSnapshot, ref MODULEENTRY32W lpme);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Module32NextW(IntPtr hSnapshot, ref MODULEENTRY32W lpme);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
