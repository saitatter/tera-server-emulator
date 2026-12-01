// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;

namespace Tera.Launcher.Services;

public sealed class LauncherConfig
{
    public string ClientExePath { get; set; } = Path.Combine("client", "Binaries", "TERA.exe");
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 7801;
    public string Account { get; set; } = "dev";
    public string Language { get; set; } = "EUR";
    public int ClientCount { get; set; } = 1;
    public bool AutoTileMultibox { get; set; } = true;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string DefaultConfigPath => Path.Combine(ResolveRepoOrBaseRoot(), "data", "launcher_config.json");

    public static string ResolveRepoOrBaseRoot()
    {
        var dir = new DirectoryInfo(Environment.CurrentDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TeraServerEmulator.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return AppContext.BaseDirectory;
    }

    public static LauncherConfig Load(string? path = null)
    {
        string target = path ?? DefaultConfigPath;
        try
        {
            if (File.Exists(target))
            {
                string json = File.ReadAllText(target);
                var cfg = JsonSerializer.Deserialize<LauncherConfig>(json);
                if (cfg is not null)
                {
                    cfg.ClientCount = Math.Clamp(cfg.ClientCount, MultiboxManager.MinClients, MultiboxManager.MaxClients);
                    if (cfg.Port is < 1 or > 65535) cfg.Port = 7801;
                    return cfg;
                }
            }
        }
        catch { }

        return new LauncherConfig();
    }

    public void Save(string? path = null)
    {
        string target = path ?? DefaultConfigPath;
        string? dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(target, JsonSerializer.Serialize(this, JsonOpts));
    }

    public static string? InferDataCenterPath(string clientExePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(clientExePath))
                return null;
            string? binDir = Path.GetDirectoryName(clientExePath);
            if (string.IsNullOrEmpty(binDir))
                return null;
            string clientRoot = Directory.GetParent(binDir)?.FullName ?? binDir;
            string dcPath = Path.Combine(clientRoot, "S1Game", "S1Data", "DataCenter_Final_EUR.dat");
            return File.Exists(dcPath) ? dcPath : null;
        }
        catch
        {
            return null;
        }
    }
}
