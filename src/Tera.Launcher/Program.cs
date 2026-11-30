// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Launcher;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string clientExe = GetArg(args, "--client")
            ?? Environment.GetEnvironmentVariable("TERA_CLIENT_EXE")
            ?? @"C:\Games\Tera-115.02-GF\Tera\Client\Binaries\TERA.exe";
        string account = GetArg(args, "--account") ?? "dev";
        string host = GetArg(args, "--host") ?? "127.0.0.1";
        uint port = uint.TryParse(GetArg(args, "--port"), out uint p) ? p : 7801u;
        string lang = GetArg(args, "--lang") ?? "EUR";

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(clientExe, account, host, port, lang));
        return 0;
    }

    private static string? GetArg(string[] arguments, string flag)
    {
        for (int i = 0; i < arguments.Length - 1; i++)
        {
            if (string.Equals(arguments[i], flag, StringComparison.OrdinalIgnoreCase))
                return arguments[i + 1];
        }
        return null;
    }
}
