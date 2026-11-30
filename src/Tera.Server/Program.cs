// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Server;
using Tera.Server.Dispatching;
using Tera.Server.Handlers;

var config = new ServerConfig
{
    BindAddress = Environment.GetEnvironmentVariable("TERA_BIND_ADDRESS") ?? "127.0.0.1",
    Port = int.TryParse(Environment.GetEnvironmentVariable("TERA_PORT"), out int port) ? port : 7801,
    ServerName = Environment.GetEnvironmentVariable("TERA_SERVER_NAME") ?? "TeraEmu-115.02",
    OpcodeMapPath = Environment.GetEnvironmentVariable("TERA_OPCODE_MAP"),
    DatabasePath = Environment.GetEnvironmentVariable("TERA_DB_PATH") ?? "data/tera.db",
    DataCenterPath = Environment.GetEnvironmentVariable("TERA_DATACENTER_PATH")
        ?? @"C:\Games\Tera-115.02-GF\Tera\Client\S1Game\S1Data\DataCenter_Final_EUR.dat"
};

OpcodeMap opcodes = !string.IsNullOrWhiteSpace(config.OpcodeMapPath) && File.Exists(config.OpcodeMapPath)
    ? OpcodeMap.LoadFromFile(config.OpcodeMapPath)
    : OpcodeMap.CreateDefault();

ICharacterStore characterStore = new SqliteCharacterStore(config.DatabasePath);
IInventoryStore inventoryStore = new SqliteInventoryStore(config.DatabasePath);
IQuestStore questStore = new SqliteQuestStore(config.DatabasePath);
IFriendStore friendStore = new SqliteFriendStore(config.DatabasePath);
var world = new WorldManager();
var parties = new PartyManager();

GameDataCatalog catalog = GameDataCatalog.Empty;
string gameDataCacheDir = Path.Combine("data", "game_data");
if (Directory.Exists(gameDataCacheDir) || File.Exists(config.DataCenterPath))
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    catalog = GameDataCatalog.LoadOrBuildCache(config.DataCenterPath, gameDataCacheDir);
    sw.Stop();
    Console.WriteLine($"DataCenter  : v{catalog.DataCenterVersion} ({catalog.SkillTemplateCount} skill sets, {catalog.NpcTemplateCount} NPCs, {catalog.SpawnPointCount} spawns, {catalog.QuestCount} quests) loaded in {sw.ElapsedMilliseconds} ms");
}
else
{
    Console.WriteLine("DataCenter  : not found (running with fallback starter skills)");
}

var worldHandlers = new WorldHandlers(characterStore, world, catalog);
var inventoryHandlers = new InventoryHandlers(inventoryStore, world, worldHandlers);
var questHandlers = new QuestHandlers(worldHandlers, world, catalog, questStore, inventoryHandlers);
var socialHandlers = new SocialHandlers(world, parties, friendStore);
var gmService = new GmCommandService(world, worldHandlers, catalog);
worldHandlers.AttachGmService(gmService);
worldHandlers.AttachInventoryHandlers(inventoryHandlers);
worldHandlers.AttachQuestHandlers(questHandlers);
gmService.AttachInventoryHandlers(inventoryHandlers);
gmService.AttachSocialHandlers(socialHandlers);

var dispatcher = new PacketDispatcher();
dispatcher.RegisterModule(new SystemHandlers());
dispatcher.RegisterModule(new LobbyHandlers(characterStore));
dispatcher.RegisterModule(worldHandlers);
dispatcher.RegisterModule(inventoryHandlers);
var combatHandlers = new CombatHandlers(world, worldHandlers);
combatHandlers.RegisterMonsterKilledHook(inventoryHandlers.OnMonsterKilledAsync);
combatHandlers.RegisterMonsterKilledHook(questHandlers.OnMonsterKilledAsync);
dispatcher.RegisterModule(combatHandlers);
dispatcher.RegisterModule(questHandlers);
dispatcher.RegisterModule(socialHandlers);

Console.WriteLine("=== tera-server-emulator (AGPL-3.0) ===");
Console.WriteLine($"Server Name : {config.ServerName}");
Console.WriteLine($"Listen      : {config.BindAddress}:{config.Port}");
Console.WriteLine($"Database    : {Path.GetFullPath(config.DatabasePath)}");
Console.WriteLine($"Opcodes     : {opcodes.Count} loaded ({dispatcher.HandlerCount} handlers registered)");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    Console.WriteLine("Shutting down...");
    cts.Cancel();
};

var gmBridge = new GmBridgeServer("http://127.0.0.1:7802/", config, world, gmService);
_ = Task.Run(() => gmBridge.RunAsync(cts.Token), cts.Token);

var listener = new TcpListener(IPAddress.Parse(config.BindAddress), config.Port);
listener.Start();

long nextSessionId = 0;
var activeTasks = new List<Task>();

try
{
    while (!cts.Token.IsCancellationRequested)
    {
        TcpClient tcp = await listener.AcceptTcpClientAsync(cts.Token);
        tcp.NoDelay = true;

        long id = Interlocked.Increment(ref nextSessionId);
        var session = new ClientSession(id, tcp, opcodes, config, characterStore, world, dispatcher);
        activeTasks.Add(Task.Run(() => session.RunAsync(cts.Token), cts.Token));
    }
}
catch (OperationCanceledException)
{
    // Graceful shutdown
}
finally
{
    listener.Stop();
    await Task.WhenAll(activeTasks.Where(t => !t.IsCompleted));
}
