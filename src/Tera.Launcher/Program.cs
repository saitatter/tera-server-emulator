// SPDX-License-Identifier: AGPL-3.0-only

using Avalonia;
using Tera.Launcher.Services;

namespace Tera.Launcher;

public sealed record LauncherStartupOptions(
    string? ClientExeOverride,
    string? AccountOverride,
    string? HostOverride,
    int? PortOverride,
    string? LanguageOverride,
    int? ClientCountOverride);

internal static class Program
{
    internal static LauncherStartupOptions StartupOptions { get; private set; } =
        new(null, null, null, null, null, null);

    [STAThread]
    public static int Main(string[] args)
    {
        string? clientExe = GetArg(args, "--client") ?? Environment.GetEnvironmentVariable("TERA_CLIENT_EXE");
        string? account = GetArg(args, "--account");
        string? host = GetArg(args, "--host");
        int? port = int.TryParse(GetArg(args, "--port"), out int parsedPort) ? parsedPort : null;
        string? lang = GetArg(args, "--lang");
        int? clients = int.TryParse(GetArg(args, "--clients"), out int parsedClients)
            ? Math.Clamp(parsedClients, MultiboxManager.MinClients, MultiboxManager.MaxClients)
            : null;

        StartupOptions = new LauncherStartupOptions(clientExe, account, host, port, lang, clients);

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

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
