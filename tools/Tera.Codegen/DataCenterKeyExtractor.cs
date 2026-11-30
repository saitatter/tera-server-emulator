// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Tera.Codegen;

/// <summary>
/// Read-only memory scanner for a running TERA.exe (GF 115.02 x64) process to locate
/// the 16-byte DataCenter AES-128-CFB key and IV from the unpacked mov [r11-0x48..0x58], imm32 sequence.
/// </summary>
public static class DataCenterKeyExtractor
{
    private const uint PROCESS_VM_READ = 0x0010;
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;

    public static (byte[] Key, byte[] Iv)? ExtractFromRunningTera()
    {
        var procs = Process.GetProcessesByName("TERA");
        if (procs.Length == 0)
            return null;

        using var proc = procs[0];
        IntPtr baseAddr = proc.MainModule!.BaseAddress;
        int moduleSize = proc.MainModule.ModuleMemorySize;

        IntPtr hProc = OpenProcess(PROCESS_VM_READ | PROCESS_QUERY_INFORMATION, false, proc.Id);
        if (hProc == IntPtr.Zero)
            throw new InvalidOperationException($"OpenProcess failed (Win32 error {Marshal.GetLastWin32Error()}).");

        try
        {
            const int chunkSize = 1024 * 1024;
            byte[] buf = new byte[chunkSize];
            long end = baseAddr.ToInt64() + moduleSize;

            for (long addr = baseAddr.ToInt64(); addr < end; addr += chunkSize - 64)
            {
                int toRead = (int)Math.Min(chunkSize, end - addr);
                if (!ReadProcessMemory(hProc, (IntPtr)addr, buf, toRead, out int read) || read < 64)
                    continue;

                // Pattern: mov dword ptr [r11 - 0x48], imm32 (41 C7 43 B8 xx xx xx xx)
                //          mov dword ptr [r11 - 0x44], imm32 (41 C7 43 BC xx xx xx xx)
                //          mov dword ptr [r11 - 0x40], imm32 (41 C7 43 C0 xx xx xx xx)
                //          mov dword ptr [r11 - 0x3C], imm32 (41 C7 43 C4 xx xx xx xx)
                //          mov dword ptr [r11 - 0x58], imm32 (41 C7 43 A8 xx xx xx xx)
                //          mov dword ptr [r11 - 0x54], imm32 (41 C7 43 AC xx xx xx xx)
                //          mov dword ptr [r11 - 0x50], imm32 (41 C7 43 B0 xx xx xx xx)
                //          mov dword ptr [r11 - 0x4C], imm32 (41 C7 43 B4 xx xx xx xx)
                for (int i = 0; i <= read - 64; i++)
                {
                    if (buf[i] == 0x41 && buf[i + 1] == 0xC7 && buf[i + 2] == 0x43 && buf[i + 3] == 0xB8
                        && buf[i + 8] == 0x41 && buf[i + 9] == 0xC7 && buf[i + 10] == 0x43 && buf[i + 11] == 0xBC
                        && buf[i + 16] == 0x41 && buf[i + 17] == 0xC7 && buf[i + 18] == 0x43 && buf[i + 19] == 0xC0
                        && buf[i + 24] == 0x41 && buf[i + 25] == 0xC7 && buf[i + 26] == 0x43 && buf[i + 27] == 0xC4
                        && buf[i + 32] == 0x41 && buf[i + 33] == 0xC7 && buf[i + 34] == 0x43 && buf[i + 35] == 0xA8
                        && buf[i + 40] == 0x41 && buf[i + 41] == 0xC7 && buf[i + 42] == 0x43 && buf[i + 43] == 0xAC
                        && buf[i + 48] == 0x41 && buf[i + 49] == 0xC7 && buf[i + 50] == 0x43 && buf[i + 51] == 0xB0
                        && buf[i + 56] == 0x41 && buf[i + 57] == 0xC7 && buf[i + 58] == 0x43 && buf[i + 59] == 0xB4)
                    {
                        byte[] key = new byte[16];
                        byte[] iv = new byte[16];
                        for (int w = 0; w < 4; w++)
                        {
                            Buffer.BlockCopy(buf, i + w * 8 + 4, key, w * 4, 4);
                            Buffer.BlockCopy(buf, i + 32 + w * 8 + 4, iv, w * 4, 4);
                        }
                        Console.WriteLine($"[extract-dc-key] Found key/IV at VA 0x{addr + i:X} (RVA 0x{addr + i - baseAddr.ToInt64():X})");
                        return (key, iv);
                    }
                }
            }

            return null;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, int dwSize, out int lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
