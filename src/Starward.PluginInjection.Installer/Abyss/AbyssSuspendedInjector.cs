using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Starward.PluginInjection;

namespace Starward.PluginInjection.Installer.Abyss;

internal static class AbyssSuspendedInjector
{
    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint MEM_COMMIT = 0x00001000;
    private const uint MEM_RESERVE = 0x00002000;
    private const uint MEM_RELEASE = 0x00008000;
    private const uint PAGE_READWRITE = 0x04;
    private const uint WAIT_OBJECT_0 = 0;
    private const uint WAIT_TIMEOUT = 0x102;
    private const uint SEM_FAILCRITICALERRORS = 0x0001;
    private const uint SEM_NOOPENFILEERRORBOX = 0x8000;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    private const uint JOB_OBJECT_LIMIT_BREAKAWAY_OK = 0x0800;

    public static AbyssInjectionAttempt LaunchAndInject(string gameExecutablePath, string arguments, string workingDirectory, IReadOnlyList<string> dllPaths, IReadOnlyList<string>? hashes = null)
    {
        var attempt = new AbyssInjectionAttempt { Time = DateTimeOffset.Now, ProcessName = Path.GetFileName(gameExecutablePath) };
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            attempt.Error = "挂起启动助手必须以 x64 Windows 进程运行。";
            return attempt;
        }
        if (!File.Exists(gameExecutablePath) || !Directory.Exists(workingDirectory) || dllPaths.Count == 0)
        {
            attempt.Error = "挂起启动所需文件或插件列表不完整。";
            return attempt;
        }
        string commandLine = $"\"{gameExecutablePath}\" {arguments}";
        SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOOPENFILEERRORBOX);
        var startup = new STARTUPINFOW { cb = (uint)Marshal.SizeOf<STARTUPINFOW>() };
        IntPtr process = IntPtr.Zero;
        IntPtr thread = IntPtr.Zero;
        IntPtr job = IntPtr.Zero;
        try
        {
            if (!CreateProcessW(gameExecutablePath, commandLine, IntPtr.Zero, IntPtr.Zero, false, CREATE_SUSPENDED, IntPtr.Zero, workingDirectory, ref startup, out PROCESS_INFORMATION info))
            {
                int createError = Marshal.GetLastWin32Error();
                attempt.Win32Error = createError;
                attempt.Error = $"挂起创建原神失败：{new Win32Exception(createError).Message}";
                return attempt;
            }
            process = info.hProcess;
            thread = info.hThread;
            attempt.ProcessId = (int)info.dwProcessId;
            job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero || !AssignProcessToJobObject(job, process))
            {
                int jobError = Marshal.GetLastWin32Error();
                TerminateProcess(process, 1);
                WaitForSingleObject(process, 3000);
                attempt.Win32Error = jobError;
                attempt.Error = $"无法建立挂起进程清理作业：{new Win32Exception(jobError).Message}";
                return attempt;
            }
            SetJobFlag(job, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE);
            var loaded = new List<string>();
            foreach (string dll in dllPaths)
            {
                if (!TryInjectDll(attempt.ProcessId, process, dll, out int error, out string? message))
                {
                    attempt.LoadedDlls = loaded;
                    attempt.FailedDll = dll;
                    attempt.Win32Error = error;
                    attempt.Error = message ?? $"注入 {Path.GetFileName(dll)} 失败。";
                    TerminateProcess(process, 1);
                    WaitForSingleObject(process, 3000);
                    return attempt;
                }
                loaded.Add(Path.GetFileName(dll));
            }
            SetJobFlag(job, 0);
            if (ResumeThread(thread) == uint.MaxValue)
            {
                int resumeError = Marshal.GetLastWin32Error();
                TerminateProcess(process, 1);
                attempt.Win32Error = resumeError;
                attempt.Error = $"恢复游戏主线程失败：{new Win32Exception(resumeError).Message}";
                return attempt;
            }
            attempt.LoadedDlls = loaded;
            if (hashes is not null)
            {
                attempt.DllHashes = hashes.ToList();
            }
            attempt.Success = true;
            return attempt;
        }
        catch (Exception ex)
        {
            if (process != IntPtr.Zero)
            {
                try { TerminateProcess(process, 1); } catch (Exception) { }
            }
            attempt.Error = $"挂起注入异常：{ex.Message}";
            return attempt;
        }
        finally
        {
            if (job != IntPtr.Zero) CloseHandle(job);
            if (thread != IntPtr.Zero) CloseHandle(thread);
            if (process != IntPtr.Zero) CloseHandle(process);
        }
    }

    private static bool TryInjectDll(int processId, IntPtr process, string dllPath, out int error, out string? message)
    {
        error = 0;
        message = null;
        byte[] bytes = Encoding.Unicode.GetBytes(dllPath + "\0");
        IntPtr remoteMemory = VirtualAllocEx(process, IntPtr.Zero, (nuint)bytes.Length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (remoteMemory == IntPtr.Zero)
        {
            error = Marshal.GetLastWin32Error();
            message = $"无法在挂起进程中分配内存：{new Win32Exception(error).Message}";
            return false;
        }
        IntPtr remoteThread = IntPtr.Zero;
        bool remoteThreadMayStillRun = false;
        try
        {
            if (!WriteProcessMemory(process, remoteMemory, bytes, (nuint)bytes.Length, out nuint written) || written != (nuint)bytes.Length)
            {
                error = Marshal.GetLastWin32Error();
                message = $"写入挂起进程内存失败：{new Win32Exception(error).Message}";
                return false;
            }
            IntPtr kernel32 = GetModuleHandleW("kernel32.dll");
            IntPtr loadLibrary = kernel32 == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(kernel32, "LoadLibraryW");
            if (loadLibrary == IntPtr.Zero)
            {
                error = Marshal.GetLastWin32Error();
                message = "无法定位 kernel32!LoadLibraryW。";
                return false;
            }
            remoteThread = CreateRemoteThread(process, IntPtr.Zero, 0, loadLibrary, remoteMemory, 0, out _);
            if (remoteThread == IntPtr.Zero)
            {
                error = Marshal.GetLastWin32Error();
                message = $"创建远程线程失败：{new Win32Exception(error).Message}";
                return false;
            }
            uint wait = WaitForSingleObject(remoteThread, 15000);
            if (wait == WAIT_TIMEOUT)
            {
                remoteThreadMayStillRun = true;
                message = $"{Path.GetFileName(dllPath)} 的 LoadLibraryW 超时。";
                return false;
            }
            if (wait != WAIT_OBJECT_0)
            {
                remoteThreadMayStillRun = true;
                error = Marshal.GetLastWin32Error();
                message = $"等待 LoadLibraryW 失败：{new Win32Exception(error).Message}";
                return false;
            }
            if (!GetExitCodeThread(remoteThread, out uint moduleHandleLow) || moduleHandleLow == 0)
            {
                error = Marshal.GetLastWin32Error();
                message = $"{Path.GetFileName(dllPath)} 加载失败：DllMain 返回失败、依赖缺失或架构不匹配。";
                return false;
            }
            RemoteModuleCheck verified = RemoteModuleVerifier.WaitForModuleAsync(processId, dllPath, 1500).GetAwaiter().GetResult();
            if (!verified.Found || !verified.MatchesExpected)
            {
                message = $"{Path.GetFileName(dllPath)} 的模块路径验证失败。";
                return false;
            }
            return true;
        }
        finally
        {
            if (remoteThread != IntPtr.Zero) CloseHandle(remoteThread);
            if (remoteMemory != IntPtr.Zero && !remoteThreadMayStillRun) VirtualFreeEx(process, remoteMemory, 0, MEM_RELEASE);
        }
    }

    private static void SetJobFlag(IntPtr job, uint flags)
    {
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = flags;
        if (!SetInformationJobObject(job, 9, ref info, (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public uint cb;
        public IntPtr lpReserved, lpDesktop, lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public ushort wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public uint dwProcessId, dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string? app, string commandLine, IntPtr processAttrs, IntPtr threadAttrs, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, IntPtr environment, string? currentDirectory, ref STARTUPINFOW startup, out PROCESS_INFORMATION info);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, nuint size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualFreeEx(IntPtr process, IntPtr address, nuint size, uint freeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteProcessMemory(IntPtr process, IntPtr address, byte[] buffer, nuint size, out nuint written);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateRemoteThread(IntPtr process, IntPtr threadAttrs, nuint stackSize, IntPtr start, IntPtr parameter, uint flags, out uint threadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetErrorMode(uint mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeThread(IntPtr thread, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint length);
}
