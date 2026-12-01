// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Server;

var config = new ServerConfig
{
    BindAddress = Environment.GetEnvironmentVariable("TERA_BIND_ADDRESS") ?? "127.0.0.1",
    Port = int.TryParse(Environment.GetEnvironmentVariable("TERA_PORT"), out int port) ? port : 7801,
    ServerName = Environment.GetEnvironmentVariable("TERA_SERVER_NAME") ?? "TeraEmu-115.02",
    OpcodeMapPath = Environment.GetEnvironmentVariable("TERA_OPCODE_MAP"),
    DatabasePath = Environment.GetEnvironmentVariable("TERA_DB_PATH") ?? "data/tera.db",
    SoloZoneIds = (Environment.GetEnvironmentVariable("TERA_SOLO_ZONES") ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(value => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)).ToHashSet(),
    Gameplay = Environment.GetEnvironmentVariable("TERA_GAMEPLAY_RULES_PATH") is { Length: > 0 } rulesPath
        ? GameplayRules.Load(rulesPath)
        : GameplayRules.Default,
    Patches = ClientPatches.LoadOrDefault(Environment.GetEnvironmentVariable("TERA_CLIENT_PATCHES_PATH")),
    DataCenterPath = Environment.GetEnvironmentVariable("TERA_DATACENTER_PATH")
        ?? Path.Combine("client", "S1Game", "S1Data", "DataCenter_Final_EUR.dat")
};

OpcodeMap opcodes = !string.IsNullOrWhiteSpace(config.OpcodeMapPath) && File.Exists(config.OpcodeMapPath)
    ? OpcodeMap.LoadFromFile(config.OpcodeMapPath)
    : OpcodeMap.CreateDefault();

GameDataCatalog catalog = GameDataCatalog.Empty;
string gameDataCacheDir = Path.Combine("data", "game_data");
bool useDefaultWorldContent = false;
if (Environment.GetEnvironmentVariable("TERA_GAME_DATA_PATH") is { Length: > 0 } catalogPath)
{
    if (!Directory.Exists(catalogPath))
        throw new DirectoryNotFoundException(catalogPath);
    catalog = GameDataCatalog.LoadFromDirectory(catalogPath);
    useDefaultWorldContent = catalog.DataCenterVersion == 387463;
}
else if (Directory.Exists(gameDataCacheDir) || File.Exists(config.DataCenterPath))
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    catalog = GameDataCatalog.LoadOrBuildCache(config.DataCenterPath, gameDataCacheDir);
    useDefaultWorldContent = true;
    sw.Stop();
    Console.WriteLine($"DataCenter  : v{catalog.DataCenterVersion} ({catalog.SkillTemplateCount} skill sets, {catalog.NpcTemplateCount} NPCs, {catalog.SpawnPointCount} spawns, {catalog.QuestCount} quests, {catalog.ShopItemCount} shop items) loaded in {sw.ElapsedMilliseconds} ms");
}
else
{
    Console.WriteLine("DataCenter  : not found (running with fallback starter skills)");
}

string? worldContentPath = Environment.GetEnvironmentVariable("TERA_WORLD_CONTENT_PATH");
WorldContent? worldContent = null;
if (!string.IsNullOrWhiteSpace(worldContentPath))
    worldContent = WorldContent.Load(worldContentPath);
else if (useDefaultWorldContent)
{
    string localContent = Path.Combine("data", "world_content.local.json");
    string defaultContent = Path.Combine("config", "world_content.json");
    worldContent = File.Exists(localContent) ? WorldContent.Load(localContent)
        : File.Exists(defaultContent) ? WorldContent.Load(defaultContent) : WorldContent.LoadDefault();
}
if (worldContent is not null)
{
    catalog.ApplyWorldContent(worldContent);
    Console.WriteLine($"World content: {worldContent.NpcPhases.Length} NPC phase entries, {worldContent.WorkEffects.Length} work effect entries");
}

var game = new GameServer(config, opcodes, catalog);

Console.WriteLine("=== tera-server-emulator (AGPL-3.0) ===");
Console.WriteLine($"Server Name : {config.ServerName}");
Console.WriteLine($"Listen      : {config.BindAddress}:{config.Port}");
Console.WriteLine($"Database    : {Path.GetFullPath(config.DatabasePath)}");
Console.WriteLine($"Opcodes     : {opcodes.Count} loaded ({game.HandlerCount} handlers registered)");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    Console.WriteLine("Shutting down...");
    cts.Cancel();
};

var listener = new TcpListener(IPAddress.Parse(config.BindAddress), config.Port);
listener.Start();
var gmBridge = new GmBridgeServer(GmBridgeServer.Prefix, config, game.World, game.Gm);
Task gmTask = gmBridge.RunAsync(cts.Token);
Task simulationTask = game.RunSimulationAsync(cts.Token);

long nextSessionId = 0;
var activeTasks = new List<Task>();

try
{
    while (!cts.Token.IsCancellationRequested)
    {
        TcpClient tcp = await listener.AcceptTcpClientAsync(cts.Token);
        tcp.NoDelay = true;

        long id = Interlocked.Increment(ref nextSessionId);
        var session = game.CreateSession(id, tcp);
        activeTasks.RemoveAll(t => t.IsCompletedSuccessfully);
        activeTasks.Add(session.RunAsync(cts.Token));
    }
}
catch (OperationCanceledException)
{
    // Graceful shutdown
}
finally
{
    foreach (var session in game.World.GetOnlineSessions())
        session.TryPersistLocationIfMoved(Environment.TickCount64, minIntervalMs: 0);
    cts.Cancel();
    listener.Stop();
    await Task.WhenAll(activeTasks.Append(gmTask).Append(simulationTask));
}
