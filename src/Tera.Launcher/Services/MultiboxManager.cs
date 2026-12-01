// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Tera.Launcher.Services;

/// <summary>
/// Multiboxing support for running 1..4 unmodified TERA.exe instances simultaneously:
/// builds per-client account names, closes single-instance Mutant handles in running clients,
/// and tiles game windows across the desktop work area.
/// </summary>
public static class MultiboxManager
{
    public const int MinClients = 1;
    public const int MaxClients = 4;

    private const uint PROCESS_DUP_HANDLE = 0x0040;
    private const uint DUPLICATE_CLOSE_SOURCE = 0x0001;
    private const uint DUPLICATE_SAME_ACCESS = 0x0002;
    private const int SystemExtendedHandleInformation = 64;
    private const int ObjectNameInformation = 1;
    private const int ObjectTypeInformation = 2;
    private const uint STATUS_INFO_LENGTH_MISMATCH = 0xC0000004;
    private const uint SPI_GETWORKAREA = 0x0030;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const int SW_RESTORE = 9;

    // Known TERA / UE3 single-instance mutex substrings (case-insensitive)
    private static readonly string[] TeraMutexHints =
    [
        "TERA",
        "S1Game",
        "LaunchUnrealUWindowsClient",
        "Bluehole"
    ];

    public static IReadOnlyList<string> BuildAccountNames(string baseAccount, int count)
    {
        int clamped = Math.Clamp(count, MinClients, MaxClients);
        string clean = string.IsNullOrWhiteSpace(baseAccount) ? "dev" : baseAccount.Trim();
        var list = new List<string>(clamped) { clean };
        for (int i = 2; i <= clamped; i++)
            list.Add($"{clean}_{i}");
        return list;
    }

    public static IReadOnlyList<int> GetRunningTeraPids()
    {
        var pids = new List<int>();
        try
        {
            foreach (var proc in Process.GetProcessesByName("TERA"))
            {
                try
                {
                    if (!proc.HasExited)
                        pids.Add(proc.Id);
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch { }
        return pids;
    }

    /// <summary>
    /// Closes TERA single-instance Mutant handles inside a running client process so another
    /// TERA.exe instance can launch without tripping a single-instance mutex check.
    /// Only Mutant objects are name-queried so named pipes can never deadlock.
    /// </summary>
    public static IReadOnlyList<string> ReleaseInstanceMutexes(int pid)
    {
        var closed = new List<string>();
        if (!OperatingSystem.IsWindows() || pid <= 0)
            return closed;

        IntPtr hProc = OpenProcess(PROCESS_DUP_HANDLE, false, (uint)pid);
        if (hProc == IntPtr.Zero)
            return closed;

        try
        {
            IntPtr hSelf = GetCurrentProcess();
            foreach (IntPtr handleVal in EnumerateProcessHandles((uint)pid))
            {
                if (!DuplicateHandle(hProc, handleVal, hSelf, out IntPtr localHandle, 0, false, DUPLICATE_SAME_ACCESS))
                    continue;

                string? mutexName = null;
                try
                {
                    string typeName = QueryObjectString(localHandle, ObjectTypeInformation);
                    if (!string.Equals(typeName, "Mutant", StringComparison.Ordinal))
                        continue;

                    string fullName = QueryObjectString(localHandle, ObjectNameInformation);
                    if (string.IsNullOrEmpty(fullName))
                        continue;

                    string shortName = fullName.Contains('\\')
                        ? fullName[(fullName.LastIndexOf('\\') + 1)..]
                        : fullName;

                    if (TeraMutexHints.Any(hint => shortName.Contains(hint, StringComparison.OrdinalIgnoreCase)))
                        mutexName = shortName;
                }
                finally
                {
                    CloseHandle(localHandle);
                }

                if (mutexName is not null)
                {
                    if (DuplicateHandle(hProc, handleVal, IntPtr.Zero, out _, 0, false, DUPLICATE_CLOSE_SOURCE))
                        closed.Add(mutexName);
                }
            }
        }
        catch
        {
            // Best-effort: never fail launch if handle inspection is denied
        }
        finally
        {
            CloseHandle(hProc);
        }

        return closed;
    }

    public static int TileClientWindows(IReadOnlyList<int> pids)
    {
        if (!OperatingSystem.IsWindows() || pids.Count == 0)
            return 0;

        var hwnds = new List<IntPtr>();
        foreach (int pid in pids)
        {
            IntPtr hwnd = FindMainWindowForPid((uint)pid);
            if (hwnd != IntPtr.Zero)
                hwnds.Add(hwnd);
        }

        if (hwnds.Count == 0)
            return 0;

        if (!SystemParametersInfoW(SPI_GETWORKAREA, 0, out RECT work, 0))
            return 0;

        int workW = work.Right - work.Left;
        int workH = work.Bottom - work.Top;
        int cols = hwnds.Count <= 1 ? 1 : 2;
        int rows = hwnds.Count <= 2 ? 1 : 2;
        int cellW = Math.Max(640, workW / cols);
        int cellH = Math.Max(480, workH / rows);

        int tiled = 0;
        for (int i = 0; i < hwnds.Count; i++)
        {
            int col = i % cols;
            int row = i / cols;
            int x = work.Left + col * cellW;
            int y = work.Top + row * cellH;
            ShowWindow(hwnds[i], SW_RESTORE);
            if (SetWindowPos(hwnds[i], IntPtr.Zero, x, y, cellW, cellH, SWP_NOZORDER | SWP_SHOWWINDOW))
                tiled++;
        }

        return tiled;
    }

    private static IntPtr FindMainWindowForPid(uint targetPid)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((hwnd, lParam) =>
        {
            if (!IsWindowVisible(hwnd))
                return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == targetPid && GetWindow(hwnd, 4 /* GW_OWNER */) == IntPtr.Zero)
            {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static List<IntPtr> EnumerateProcessHandles(uint targetPid)
    {
        var result = new List<IntPtr>();
        int size = 1 << 20;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            while (true)
            {
                uint status = NtQuerySystemInformation(SystemExtendedHandleInformation, buffer, (uint)size, out uint needed);
                if (status == 0)
                    break;
                if (status != STATUS_INFO_LENGTH_MISMATCH)
                    return result;

                Marshal.FreeHGlobal(buffer);
                size = Math.Max(size * 2, (int)needed + 0x10000);
                buffer = Marshal.AllocHGlobal(size);
            }

            long count = IntPtr.Size == 8 ? Marshal.ReadInt64(buffer) : Marshal.ReadInt32(buffer);
            int headerSize = IntPtr.Size * 2;
            int entrySize = Marshal.SizeOf<SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>();
            IntPtr cursor = IntPtr.Add(buffer, headerSize);

            for (long i = 0; i < count; i++)
            {
                var entry = Marshal.PtrToStructure<SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>(cursor);
                if (entry.UniqueProcessId == (UIntPtr)targetPid)
                    result.Add((IntPtr)(long)entry.HandleValue);
                cursor = IntPtr.Add(cursor, entrySize);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return result;
    }

    private static string QueryObjectString(IntPtr handle, int infoClass)
    {
        const int bufSize = 0x1000;
        IntPtr buf = Marshal.AllocHGlobal(bufSize);
        try
        {
            if (NtQueryObject(handle, infoClass, buf, bufSize, out _) != 0)
                return string.Empty;

            var us = Marshal.PtrToStructure<UNICODE_STRING>(buf);
            if (us.Buffer == IntPtr.Zero || us.Length == 0)
                return string.Empty;

            return Marshal.PtrToStringUni(us.Buffer, us.Length / 2) ?? string.Empty;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX
    {
        public IntPtr Object;
        public UIntPtr UniqueProcessId;
        public UIntPtr HandleValue;
        public uint GrantedAccess;
        public ushort CreatorBackTraceIndex;
        public ushort ObjectTypeIndex;
        public uint HandleAttributes;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("ntdll.dll")]
    private static extern uint NtQuerySystemInformation(int systemInformationClass, IntPtr systemInformation, uint systemInformationLength, out uint returnLength);

    [DllImport("ntdll.dll")]
    private static extern uint NtQueryObject(IntPtr handle, int objectInformationClass, IntPtr objectInformation, int objectInformationLength, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(
        IntPtr hSourceProcessHandle, IntPtr hSourceHandle, IntPtr hTargetProcessHandle,
        out IntPtr lpTargetHandle, uint dwDesiredAccess, bool bInheritHandle, uint dwOptions);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, out RECT pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
