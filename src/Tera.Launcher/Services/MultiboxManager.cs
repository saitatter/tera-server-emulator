// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Tera.Launcher.Services;

public readonly record struct TileRect(int X, int Y, int Width, int Height);

/// <summary>
/// Multiboxing support for running 1..4 unmodified TERA.exe instances simultaneously:
/// builds per-client account names, forces windowed mode in S1Option.ini/S1SystemSettings.ini,
/// closes single-instance Mutant handles in running clients, and tiles game windows across the desktop.
/// </summary>
public static partial class MultiboxManager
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
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const int SW_RESTORE = 9;
    private const int GWL_STYLE = -16;
    private const long WS_CAPTION = 0x00C00000L;
    private const long WS_THICKFRAME = 0x00040000L;
    private const long WS_MINIMIZEBOX = 0x00020000L;
    private const long WS_MAXIMIZEBOX = 0x00010000L;
    private const long WS_SYSMENU = 0x00080000L;
    private const long WS_POPUP = 0x80000000L;
    private const long WS_MAXIMIZE = 0x01000000L;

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
    /// Computes side-by-side (2x1) or grid (2x2) tile rectangles across the primary desktop work area.
    /// </summary>
    public static IReadOnlyList<TileRect> ComputeTileRects(int count)
    {
        int clamped = Math.Clamp(count, MinClients, MaxClients);
        int left = 0, top = 0, workW = 1920, workH = 1040;

        if (OperatingSystem.IsWindows() && SystemParametersInfoW(SPI_GETWORKAREA, 0, out RECT work, 0))
        {
            left = work.Left;
            top = work.Top;
            workW = Math.Max(800, work.Right - work.Left);
            workH = Math.Max(600, work.Bottom - work.Top);
        }

        int cols = clamped <= 1 ? 1 : 2;
        int rows = clamped <= 2 ? 1 : 2;
        int cellW = Math.Max(640, workW / cols);
        int cellH = Math.Max(480, workH / rows);

        var rects = new List<TileRect>(clamped);
        for (int i = 0; i < clamped; i++)
        {
            int col = i % cols;
            int row = i / cols;
            rects.Add(new TileRect(left + col * cellW, top + row * cellH, cellW, cellH));
        }
        return rects;
    }

    /// <summary>
    /// Picks a crisp standard resolution that TERA/UE3 natively supports and that fits inside a tile cell.
    /// </summary>
    public static (int Width, int Height) ChooseWindowedResolution(int cellWidth, int cellHeight)
    {
        // Standard resolutions supported by TERA GF 115.02 without falling back
        (int W, int H)[] candidates =
        [
            (1920, 1080),
            (1600, 900),
            (1280, 720),
            (1024, 768),
            (800, 600)
        ];

        foreach (var (w, h) in candidates)
        {
            if (w <= cellWidth && h <= cellHeight)
                return (w, h);
        }

        return (800, 600);
    }

    /// <summary>
    /// Ensures TERA's S1Option.ini and S1SystemSettings.ini are configured for windowed mode
    /// (SCREENMODE=2, IS_FULLSCREEN=False) at a clean standard 16:9 resolution before launching 2+ clients.
    /// In GF 115.02 S1Option.ini: SCREENMODE=0 is Exclusive Fullscreen, 1 is Fullscreen (Windowed), 2 is Windowed.
    /// </summary>
    public static bool EnsureWindowedModeForMultibox(string clientExePath, int targetWidth, int targetHeight, Action<string>? log = null)
    {
        try
        {
            string? binDir = Path.GetDirectoryName(clientExePath);
            if (string.IsNullOrEmpty(binDir)) return false;
            string clientRoot = Directory.GetParent(binDir)?.FullName ?? binDir;
            string configDir = Path.Combine(clientRoot, "S1Game", "Config");
            if (!Directory.Exists(configDir)) return false;

            var (resW, resH) = ChooseWindowedResolution(targetWidth, targetHeight);
            bool modified = false;

            string s1Option = Path.Combine(configDir, "S1Option.ini");
            if (File.Exists(s1Option))
            {
                string text = File.ReadAllText(s1Option);
                string updated = text;
                updated = ReplaceIniKey(updated, "IS_FULLSCREEN", "False");
                updated = ReplaceIniKey(updated, "SCREENMODE", "2");
                updated = ReplaceIniKey(updated, "RESOLUTION_X", resW.ToString());
                updated = ReplaceIniKey(updated, "RESOLUTION_Y", resH.ToString());
                if (!string.Equals(text, updated, StringComparison.Ordinal))
                {
                    File.WriteAllText(s1Option, updated);
                    modified = true;
                }
            }

            string s1Sys = Path.Combine(configDir, "S1SystemSettings.ini");
            if (File.Exists(s1Sys))
            {
                string text = File.ReadAllText(s1Sys);
                string updated = UpdateFirstIniSectionKeys(text, "[SystemSettings]", new Dictionary<string, string>
                {
                    ["Fullscreen"] = "False",
                    ["ResX"] = resW.ToString(),
                    ["ResY"] = resH.ToString()
                });
                if (!string.Equals(text, updated, StringComparison.Ordinal))
                {
                    File.WriteAllText(s1Sys, updated);
                    modified = true;
                }
            }

            if (modified)
                log?.Invoke($"[Multibox] Configured TERA windowed mode ({resW}x{resH}, SCREENMODE=2) in S1Option.ini / S1SystemSettings.ini.");

            return modified;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[Multibox] Warning: could not update TERA video config: {ex.Message}");
            return false;
        }
    }

    private static string ReplaceIniKey(string text, string key, string value)
    {
        var regex = new Regex($@"^({Regex.Escape(key)}\s*=\s*).*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        return regex.Replace(text, m => m.Groups[1].Value + value);
    }

    private static string UpdateFirstIniSectionKeys(string text, string sectionHeader, Dictionary<string, string> replacements)
    {
        string[] lines = text.Split('\n');
        bool inSection = false;
        bool foundSection = false;

        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                if (foundSection) break; // Only edit the first matching section
                inSection = string.Equals(trimmed, sectionHeader, StringComparison.OrdinalIgnoreCase);
                if (inSection) foundSection = true;
                continue;
            }

            if (!inSection) continue;
            int eq = trimmed.IndexOf('=');
            if (eq <= 0) continue;

            string k = trimmed[..eq].Trim();
            if (replacements.TryGetValue(k, out string? newVal))
            {
                bool hasCr = lines[i].EndsWith('\r');
                lines[i] = $"{k}={newVal}{(hasCr ? "\r" : "")}";
            }
        }

        return string.Join('\n', lines);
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

        if (!SystemParametersInfoW(SPI_GETWORKAREA, 0, out RECT work, 0))
            return 0;

        int workW = Math.Max(800, work.Right - work.Left);
        int workH = Math.Max(600, work.Bottom - work.Top);
        int cols = pids.Count <= 1 ? 1 : 2;
        int rows = pids.Count <= 2 ? 1 : 2;
        int cellW = workW / cols;
        int cellH = workH / rows;
        var (resW, resH) = ChooseWindowedResolution(cellW, cellH);

        int tiled = 0;
        for (int i = 0; i < pids.Count; i++)
        {
            IntPtr hwnd = FindGameWindowForPid((uint)pids[i]);
            if (hwnd == IntPtr.Zero)
                continue;

            ForceWindowedStyle(hwnd);
            ShowWindow(hwnd, SW_RESTORE);

            // Use the actual window outer dimensions if already at target size, else estimated chrome around resW x resH
            int winW = resW + 16;
            int winH = resH + 39;
            if (GetWindowRect(hwnd, out RECT cur))
            {
                int curW = cur.Right - cur.Left;
                int curH = cur.Bottom - cur.Top;
                if (curW >= 640 && curW <= workW) winW = curW;
                if (curH >= 480 && curH <= workH) winH = curH;
            }

            int col = i % cols;
            int row = i / cols;

            // Anchor left/right columns flush to the primary monitor's edges so windows NEVER spill onto monitor #2
            int winX = cols == 1
                ? work.Left + Math.Max(0, (workW - winW) / 2)
                : (col == 0 ? work.Left : work.Right - winW);

            int winY = rows == 1
                ? work.Top + Math.Max(0, (workH - winH) / 2)
                : (row == 0 ? work.Top : work.Bottom - winH);

            // Final strict clamp inside primary monitor work area
            winX = Math.Clamp(winX, work.Left, Math.Max(work.Left, work.Right - winW));
            winY = Math.Clamp(winY, work.Top, Math.Max(work.Top, work.Bottom - winH));

            if (SetWindowPos(hwnd, IntPtr.Zero, winX, winY, winW, winH, SWP_NOZORDER | SWP_FRAMECHANGED | SWP_SHOWWINDOW))
                tiled++;
        }

        return tiled;
    }

    /// <summary>
    /// Polls until all launched TERA.exe main game windows appear (ignoring splash screens),
    /// tiles them into their grid cells, and performs one follow-up pass once UE3 settles.
    /// </summary>
    public static async Task WaitAndTileClientWindowsAsync(
        IReadOnlyList<int> pids,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows() || pids.Count <= 1)
            return;

        var deadline = DateTime.UtcNow.AddSeconds(75);
        int lastTiled = 0;
        bool allSeen = false;

        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            await Task.Delay(2000, ct);

            int visibleGameWindows = 0;
            foreach (int pid in pids)
            {
                if (FindGameWindowForPid((uint)pid) != IntPtr.Zero)
                    visibleGameWindows++;
            }

            if (visibleGameWindows > 0)
            {
                int tiled = TileClientWindows(pids);
                if (tiled > lastTiled)
                {
                    lastTiled = tiled;
                    log?.Invoke($"[Multibox] Tiled {tiled}/{pids.Count} TERA game window(s).");
                }
            }

            if (visibleGameWindows >= pids.Count)
            {
                allSeen = true;
                break;
            }
        }

        if (allSeen && !ct.IsCancellationRequested)
        {
            // One settle pass after UE3 finishes movie/login initialization
            await Task.Delay(3500, ct);
            int finalTiled = TileClientWindows(pids);
            log?.Invoke($"[Multibox] Finalized tiling for {finalTiled}/{pids.Count} TERA window(s).");
        }
    }

    private static void ForceWindowedStyle(IntPtr hwnd)
    {
        long style = GetWindowLongPtrW(hwnd, GWL_STYLE).ToInt64();
        long newStyle = (style & ~(WS_POPUP | WS_MAXIMIZE)) | WS_CAPTION | WS_THICKFRAME | WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX;
        if (newStyle != style)
            SetWindowLongPtrW(hwnd, GWL_STYLE, new IntPtr(newStyle));
    }

    private static IntPtr FindGameWindowForPid(uint targetPid)
    {
        IntPtr ue3Window = IntPtr.Zero;
        IntPtr fallbackWindow = IntPtr.Zero;
        var classBuf = new StringBuilder(128);

        EnumWindows((hwnd, lParam) =>
        {
            if (!IsWindowVisible(hwnd))
                return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != targetPid || GetWindow(hwnd, 4 /* GW_OWNER */) != IntPtr.Zero)
                return true;

            classBuf.Clear();
            _ = GetClassNameW(hwnd, classBuf, classBuf.Capacity);
            string cls = classBuf.ToString();

            // Prefer Unreal Engine 3's actual viewport window class over Splash/helper windows
            if (cls.Contains("Unreal", StringComparison.OrdinalIgnoreCase))
            {
                ue3Window = hwnd;
                return false;
            }

            if (GetWindowRect(hwnd, out RECT rc))
            {
                int w = rc.Right - rc.Left;
                int h = rc.Bottom - rc.Top;
                if (w >= 640 && h >= 480 && !cls.Contains("Splash", StringComparison.OrdinalIgnoreCase))
                    fallbackWindow = hwnd;
            }

            return true;
        }, IntPtr.Zero);

        return ue3Window != IntPtr.Zero ? ue3Window : fallbackWindow;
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
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, out RECT pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
