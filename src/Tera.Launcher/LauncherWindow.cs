// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace Tera.Launcher;

/// <summary>
/// Hidden Win32 message window ("LAUNCHER_CLASS" / "LAUNCHER_WINDOW") that answers
/// TERA.exe's WM_COPYDATA IPC requests for account name, session ticket, and server list.
/// Supports multiboxing by resolving the sender window's PID and serving per-PID credentials.
/// </summary>
public sealed class LauncherWindow
{
    private const uint WM_COPYDATA = 0x004A;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_CLOSE = 0x0010;

    private const string ClassName = "LAUNCHER_CLASS";
    private const string WindowName = "LAUNCHER_WINDOW";

    private readonly Action<string> _log;
    private readonly WndProcDelegate _wndProc;
    private readonly ConcurrentDictionary<uint, (string Account, string Ticket)> _pidAccounts = new();

    private volatile string _defaultAccountName;
    private volatile string _defaultSessionTicket;
    private volatile byte[] _serverListPayload;

    private IntPtr _hwnd;
    private uint _threadId;
    private bool _started;

    public bool IsRunning => _started && _hwnd != IntPtr.Zero;

    public LauncherWindow(string accountName, string sessionTicket, byte[] serverListPayload, Action<string>? log = null)
    {
        _defaultAccountName = accountName;
        _defaultSessionTicket = sessionTicket;
        _serverListPayload = serverListPayload;
        _log = log ?? Console.WriteLine;
        _wndProc = WndProc; // Keep delegate alive for unmanaged callback
    }

    public void UpdateDefaults(string accountName, string sessionTicket, byte[] serverListPayload)
    {
        _defaultAccountName = accountName;
        _defaultSessionTicket = sessionTicket;
        _serverListPayload = serverListPayload;
    }

    public void RegisterClientProcess(int pid, string accountName, string sessionTicket)
    {
        if (pid > 0)
            _pidAccounts[(uint)pid] = (accountName, sessionTicket);
    }

    public void UnregisterClientProcess(int pid)
    {
        if (pid > 0)
            _pidAccounts.TryRemove((uint)pid, out _);
    }

    public Task StartAsync(CancellationToken ct)
    {
        if (_started)
            return Task.CompletedTask;

        if (!OperatingSystem.IsWindows())
        {
            _log("[IPC] Skipping Win32 LAUNCHER_CLASS window on non-Windows platform.");
            return Task.CompletedTask;
        }

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            IntPtr hInstance = GetModuleHandleW(null);

            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = hInstance,
                lpszClassName = ClassName
            };

            ushort atom = RegisterClassExW(ref wc);
            if (atom == 0)
            {
                int err = Marshal.GetLastWin32Error();
                // ERROR_CLASS_ALREADY_EXISTS (1410) can happen if a prior window wasn't unregistered yet
                if (err != 1410)
                {
                    ready.TrySetException(new InvalidOperationException($"RegisterClassExW failed: {err}"));
                    return;
                }
            }

            _hwnd = CreateWindowExW(0, ClassName, WindowName, 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
            {
                UnregisterClassW(ClassName, hInstance);
                ready.TrySetException(new InvalidOperationException($"CreateWindowExW failed: {Marshal.GetLastWin32Error()}"));
                return;
            }

            _started = true;
            ready.TrySetResult();

            using var reg = ct.Register(Stop);

            while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }

            _started = false;
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
            UnregisterClassW(ClassName, hInstance);
        })
        {
            IsBackground = true,
            Name = "TeraLauncherWndProc"
        };

        thread.Start();
        return ready.Task;
    }

    public void Stop()
    {
        if (_hwnd != IntPtr.Zero)
        {
            PostMessageW(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }
        if (_threadId != 0)
        {
            PostThreadMessageW(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }
        _started = false;
    }

    private (string Account, string Ticket, uint Pid) ResolveSenderCredentials(IntPtr senderHwnd)
    {
        _ = GetWindowThreadProcessId(senderHwnd, out uint pid);
        if (pid != 0 && _pidAccounts.TryGetValue(pid, out var assigned))
            return (assigned.Account, assigned.Ticket, pid);

        return (_defaultAccountName, _defaultSessionTicket, pid);
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_COPYDATA)
        {
            var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
            long eventId = cds.dwData.ToInt64();
            var (account, ticket, pid) = ResolveSenderCredentials(wParam);
            _log($"[IPC] WM_COPYDATA event={eventId}, size={cds.cbData}, pid={pid}, hwnd=0x{wParam:X}");

            switch (eventId)
            {
                case 1:
                {
                    byte[] payload = Encoding.Unicode.GetBytes(account);
                    SendCopyData(wParam, hwnd, 2, payload);
                    _log($"[IPC] Sent account name '{account}' to pid={pid}");
                    break;
                }
                case 3:
                {
                    byte[] payload = Encoding.UTF8.GetBytes(ticket);
                    SendCopyData(wParam, hwnd, 4, payload);
                    _log($"[IPC] Sent session ticket ({payload.Length} bytes) to pid={pid}");
                    break;
                }
                case 5:
                {
                    byte[] serverList = _serverListPayload;
                    SendCopyData(wParam, hwnd, 6, serverList);
                    _log($"[IPC] Sent server list ({serverList.Length} bytes) to pid={pid}");
                    break;
                }
                case 7:
                {
                    byte[] echo = [];
                    if (cds.cbData > 0 && cds.lpData != IntPtr.Zero)
                    {
                        echo = new byte[cds.cbData];
                        Marshal.Copy(cds.lpData, echo, 0, cds.cbData);
                    }
                    SendCopyData(wParam, hwnd, 8, echo);
                    _log($"[IPC] Acknowledged lobby/world entry ({echo.Length} bytes) for pid={pid}");
                    break;
                }
                case 1000:
                {
                    _log($"[IPC] Client pid={pid} announced startup (event 1000).");
                    break;
                }
            }

            // Always return TRUE (1) for WM_COPYDATA so TERA.exe knows the launcher handled it
            return (IntPtr)1;
        }
        else if (msg == WM_CLOSE)
        {
            PostQuitMessage(0);
            return IntPtr.Zero;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void SendCopyData(IntPtr recipientHwnd, IntPtr senderHwnd, long eventId, byte[] payload)
    {
        IntPtr buffer = payload.Length > 0 ? Marshal.AllocHGlobal(payload.Length) : IntPtr.Zero;
        try
        {
            if (payload.Length > 0)
            {
                Marshal.Copy(payload, 0, buffer, payload.Length);
            }

            var cds = new COPYDATASTRUCT
            {
                dwData = new IntPtr(eventId),
                cbData = payload.Length,
                lpData = buffer
            };

            SendMessageW(recipientHwnd, WM_COPYDATA, senderHwnd, ref cds);
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, ref COPYDATASTRUCT lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);
}
