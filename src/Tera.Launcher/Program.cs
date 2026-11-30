// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using Tera.Launcher;

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("Tera.Launcher uses Win32 WM_COPYDATA IPC and must be run on Windows.");
    return 1;
}

string? clientExe = GetArg(args, "--client") ?? Environment.GetEnvironmentVariable("TERA_CLIENT_EXE");
string account = GetArg(args, "--account") ?? "dev";
string ticket = GetArg(args, "--ticket") ?? "dev-local-ticket";
string host = GetArg(args, "--host") ?? "127.0.0.1";
uint port = uint.TryParse(GetArg(args, "--port"), out uint p) ? p : 7801u;
string lang = GetArg(args, "--lang") ?? "EUR";
string serverName = GetArg(args, "--server-name") ?? "TeraEmu-115.02";

if (string.IsNullOrWhiteSpace(clientExe) || !File.Exists(clientExe))
{
    Console.WriteLine("Usage: dotnet run --project src/Tera.Launcher -- --client \"C:\\path\\to\\Binaries\\TERA.exe\" [--account dev] [--host 127.0.0.1] [--port 7801] [--lang EUR]");
    return 1;
}

byte[] serverListPayload = ServerListEncoder.Encode(
    [
        new LauncherServerEntry(
            Id: 2800,
            Name: serverName,
            Category: "<font color=\"#ff7f00\">PvE</font>",
            Title: $"<font color=\"#ffffff\">{serverName}</font>",
            Queue: "<font color=\"#7f7f7f\">0</font>",
            Population: "<font color=\"#7fff7f\">Low</font>",
            Host: host,
            Port: port)
    ],
    lastServerId: 2800);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var window = new LauncherWindow(account, ticket, serverListPayload);
await window.StartAsync(cts.Token);

Console.WriteLine($"[Launcher] IPC window ready (LAUNCHER_CLASS).");
Console.WriteLine($"[Launcher] Starting: \"{clientExe}\" -LANGUAGEEXT={lang}");
Console.WriteLine($"[Launcher] Target  : {host}:{port} ({serverName}), account='{account}'");

var psi = new ProcessStartInfo
{
    FileName = clientExe,
    Arguments = $"-LANGUAGEEXT={lang}",
    WorkingDirectory = Path.GetDirectoryName(clientExe) ?? Environment.CurrentDirectory,
    UseShellExecute = false
};

using Process? proc = Process.Start(psi);
if (proc is null)
{
    Console.Error.WriteLine("[Launcher] Failed to start TERA.exe.");
    window.Stop();
    return 1;
}

Console.WriteLine($"[Launcher] TERA.exe started (PID {proc.Id}). Waiting for exit...");

try
{
    await proc.WaitForExitAsync(cts.Token);
    Console.WriteLine($"[Launcher] TERA.exe exited with code {proc.ExitCode}.");
}
catch (OperationCanceledException)
{
    Console.WriteLine("[Launcher] Interrupted by user.");
}
finally
{
    window.Stop();
}

return 0;

static string? GetArg(string[] arguments, string flag)
{
    for (int i = 0; i < arguments.Length - 1; i++)
    {
        if (string.Equals(arguments[i], flag, StringComparison.OrdinalIgnoreCase))
            return arguments[i + 1];
    }
    return null;
}
