using System.Collections;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using NightCodeForge.Cli.Common;

namespace NightCodeForge.Cli.Server;

internal readonly record struct WindowsJobState(
    bool InJob,
    bool QuerySucceeded,
    bool KillOnJobClose,
    bool BreakawayAllowed,
    int? QueryWin32Error);

internal readonly record struct WindowsJobBreakawayPlan(
    bool UseBreakawayFlag,
    bool WarnIfBreakawayUnavailable,
    bool FallbackWithoutBreakaway);

/// <summary>
/// Launches detached background processes on Windows using <c>CreateProcessW</c> with
/// Job Object breakaway handling and explicit diagnostic warnings when breakaway is disallowed.
/// </summary>
internal static class WindowsDetachedProcessLauncher
{
    internal const uint DetachedProcess = 0x00000008u;
    internal const uint CreateNewProcessGroup = 0x00000200u;
    internal const uint CreateUnicodeEnvironment = 0x00000400u;
    internal const uint CreateBreakawayFromJob = 0x01000000u;
    internal const uint CreateNoWindow = 0x08000000u;

    internal const uint JobObjectLimitBreakawayOk = 0x00000800u;
    internal const uint JobObjectLimitSilentBreakawayOk = 0x00001000u;
    internal const uint JobObjectLimitKillOnJobClose = 0x00002000u;

    internal const int JobObjectExtendedLimitInformationClass = 9;
    internal const int ErrorAccessDenied = 5;

    internal const string JobBreakawayWarningMessage =
        "The current Windows Job Object disallows process breakaway while terminating child processes on close (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE). " +
        "The detached server may stop when this shell exits. " +
        "For persistent hosting, run 'ncf server start --foreground' under a supervisor (Windows Scheduled Task, Windows service, or daemon manager).";

    internal static WindowsJobBreakawayPlan EvaluateJobBreakawayPlan(WindowsJobState state)
    {
        if (state.QuerySucceeded && !state.InJob)
        {
            return new WindowsJobBreakawayPlan(
                UseBreakawayFlag: false,
                WarnIfBreakawayUnavailable: false,
                FallbackWithoutBreakaway: false);
        }

        if (state.QuerySucceeded && !state.KillOnJobClose)
        {
            return new WindowsJobBreakawayPlan(
                UseBreakawayFlag: false,
                WarnIfBreakawayUnavailable: false,
                FallbackWithoutBreakaway: false);
        }

        if (state.QuerySucceeded && !state.BreakawayAllowed)
        {
            return new WindowsJobBreakawayPlan(
                UseBreakawayFlag: false,
                WarnIfBreakawayUnavailable: true,
                FallbackWithoutBreakaway: false);
        }

        return new WindowsJobBreakawayPlan(
            UseBreakawayFlag: true,
            WarnIfBreakawayUnavailable: true,
            FallbackWithoutBreakaway: true);
    }

    internal static string FormatJobBreakawayWarning(WindowsJobState jobState)
    {
        if (!jobState.QuerySucceeded && jobState.QueryWin32Error.HasValue)
        {
            return $"{JobBreakawayWarningMessage} (Job query failed with Win32 error {jobState.QueryWin32Error.Value}: {new Win32Exception(jobState.QueryWin32Error.Value).Message})";
        }

        return JobBreakawayWarningMessage;
    }

    internal static uint BuildCreationFlags(bool useBreakaway) =>
        DetachedProcess |
        CreateNewProcessGroup |
        CreateUnicodeEnvironment |
        (useBreakaway ? CreateBreakawayFromJob : 0u);

    internal static string BuildCommandLine(string fileName, IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(arguments);

        var sb = new StringBuilder();
        sb.Append(QuoteArgument(fileName));

        foreach (var arg in arguments)
        {
            sb.Append(' ');
            sb.Append(QuoteArgument(arg));
        }

        return sb.ToString();
    }

    internal static string QuoteArgument(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);

        if (argument.Length == 0)
        {
            return "\"\"";
        }

        var needsQuotes = false;
        foreach (var ch in argument)
        {
            if (ch is ' ' or '\t' or '\n' or '\v' or '\r' or '"')
            {
                needsQuotes = true;
                break;
            }
        }

        if (!needsQuotes)
        {
            return argument;
        }

        var sb = new StringBuilder(argument.Length + 2);
        sb.Append('"');

        var i = 0;
        while (i < argument.Length)
        {
            var backslashCount = 0;
            while (i < argument.Length && argument[i] == '\\')
            {
                backslashCount++;
                i++;
            }

            if (i == argument.Length)
            {
                sb.Append('\\', backslashCount * 2);
                break;
            }

            if (argument[i] == '"')
            {
                sb.Append('\\', (backslashCount * 2) + 1);
                sb.Append('"');
            }
            else
            {
                sb.Append('\\', backslashCount);
                sb.Append(argument[i]);
            }

            i++;
        }

        sb.Append('"');
        return sb.ToString();
    }

    internal static string BuildUnicodeEnvironmentBlock(IDictionary<string, string?> environmentVariables)
    {
        ArgumentNullException.ThrowIfNull(environmentVariables);

        var entries = environmentVariables
            .Where(kvp => !string.IsNullOrEmpty(kvp.Key) && kvp.Value is not null)
            .OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (entries.Count == 0)
        {
            return "\0\0";
        }

        var sb = new StringBuilder();
        foreach (var kvp in entries)
        {
            sb.Append(kvp.Key);
            sb.Append('=');
            sb.Append(kvp.Value);
            sb.Append('\0');
        }

        sb.Append('\0');
        return sb.ToString();
    }

    [SupportedOSPlatform("windows")]
    internal static bool TryStartDetached(
        ResolvedExecutable executable,
        string workingDirectory,
        out int? processId,
        out string? warning,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(executable);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        processId = null;
        warning = null;
        error = null;

        var jobState = QueryCurrentJobState();
        var plan = EvaluateJobBreakawayPlan(jobState);
        var commandLine = BuildCommandLine(executable.FileName, executable.Arguments);
        var envBlock = BuildCurrentProcessEnvironmentBlock();
        var envBytes = Encoding.Unicode.GetBytes(envBlock);

        var envHandle = GCHandle.Alloc(envBytes, GCHandleType.Pinned);
        try
        {
            var envPtr = envHandle.AddrOfPinnedObject();
            var started = TryCreateProcess(
                commandLine,
                workingDirectory,
                envPtr,
                BuildCreationFlags(plan.UseBreakawayFlag),
                out var pid,
                out var win32Error);

            if (started)
            {
                processId = pid;
                if (!plan.UseBreakawayFlag && plan.WarnIfBreakawayUnavailable)
                {
                    warning = FormatJobBreakawayWarning(jobState);
                }

                return true;
            }

            if (plan.UseBreakawayFlag && plan.FallbackWithoutBreakaway && win32Error == ErrorAccessDenied)
            {
                var fallbackStarted = TryCreateProcess(
                    commandLine,
                    workingDirectory,
                    envPtr,
                    BuildCreationFlags(useBreakaway: false),
                    out var fallbackPid,
                    out var fallbackWin32Error);

                if (fallbackStarted)
                {
                    processId = fallbackPid;
                    warning = FormatJobBreakawayWarning(jobState);
                    return true;
                }

                error = $"Failed to start '{executable.FileName}': {new Win32Exception(fallbackWin32Error).Message}";
                return false;
            }

            error = $"Failed to start '{executable.FileName}': {new Win32Exception(win32Error).Message}";
            return false;
        }
        finally
        {
            if (envHandle.IsAllocated)
            {
                envHandle.Free();
            }
        }
    }

    [SupportedOSPlatform("windows")]
    internal static WindowsJobState QueryCurrentJobState()
    {
        if (!IsProcessInJob(GetCurrentProcess(), IntPtr.Zero, out var inJob))
        {
            return new WindowsJobState(
                InJob: false,
                QuerySucceeded: false,
                KillOnJobClose: false,
                BreakawayAllowed: false,
                QueryWin32Error: Marshal.GetLastWin32Error());
        }

        if (!inJob)
        {
            return new WindowsJobState(
                InJob: false,
                QuerySucceeded: true,
                KillOnJobClose: false,
                BreakawayAllowed: false,
                QueryWin32Error: null);
        }

        var infoSize = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        var buffer = Marshal.AllocHGlobal(infoSize);
        try
        {
            var queried = QueryInformationJobObject(
                IntPtr.Zero,
                JobObjectExtendedLimitInformationClass,
                buffer,
                (uint)infoSize,
                out _);

            if (!queried)
            {
                return new WindowsJobState(
                    InJob: true,
                    QuerySucceeded: false,
                    KillOnJobClose: false,
                    BreakawayAllowed: false,
                    QueryWin32Error: Marshal.GetLastWin32Error());
            }

            var info = Marshal.PtrToStructure<JobObjectExtendedLimitInformation>(buffer);
            var flags = info.BasicLimitInformation.LimitFlags;
            return new WindowsJobState(
                InJob: true,
                QuerySucceeded: true,
                KillOnJobClose: (flags & JobObjectLimitKillOnJobClose) != 0,
                BreakawayAllowed: (flags & (JobObjectLimitBreakawayOk | JobObjectLimitSilentBreakawayOk)) != 0,
                QueryWin32Error: null);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool TryCreateProcess(
        string commandLine,
        string workingDirectory,
        IntPtr environmentBlockPtr,
        uint creationFlags,
        out int processId,
        out int win32Error)
    {
        processId = 0;
        win32Error = 0;

        var startupInfo = new StartupInfoW
        {
            cb = (uint)Marshal.SizeOf<StartupInfoW>()
        };
        var commandLineBuffer = new StringBuilder(commandLine);
        ProcessInformation processInfo = default;

        try
        {
            // DETACHED_PROCESS is mutually exclusive with CREATE_NO_WINDOW.
            // bInheritHandles = false and dwFlags = 0 preserve non-redirected stdio.
            var ok = CreateProcessW(
                lpApplicationName: null,
                lpCommandLine: commandLineBuffer,
                lpProcessAttributes: IntPtr.Zero,
                lpThreadAttributes: IntPtr.Zero,
                bInheritHandles: false,
                dwCreationFlags: creationFlags,
                lpEnvironment: environmentBlockPtr,
                lpCurrentDirectory: workingDirectory,
                ref startupInfo,
                out processInfo);

            if (!ok)
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

            processId = unchecked((int)processInfo.dwProcessId);
            return true;
        }
        finally
        {
            if (processInfo.hThread != IntPtr.Zero)
            {
                CloseHandle(processInfo.hThread);
            }

            if (processInfo.hProcess != IntPtr.Zero)
            {
                CloseHandle(processInfo.hProcess);
            }
        }
    }

    private static string BuildCurrentProcessEnvironmentBlock()
    {
        var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && !string.IsNullOrEmpty(key))
            {
                dict[key] = entry.Value as string;
            }
        }

        return BuildUnicodeEnvironmentBlock(dict);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfoW
    {
        public uint cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref StartupInfoW lpStartupInfo,
        out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(
        IntPtr processHandle,
        IntPtr jobHandle,
        [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(
        IntPtr hJob,
        int jobObjectInformationClass,
        IntPtr lpJobObjectInformation,
        uint cbJobObjectInformationLength,
        out uint lpReturnLength);
}
