// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Sockets;
using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Server.Dispatching;
using Tera.Server.Handlers;

namespace Tera.Server;

internal sealed class GameServer
{
    private readonly PacketDispatcher _dispatcher;
    private readonly ServerConfig _config;
    private readonly OpcodeMap _opcodes;
    private readonly ICharacterStore _characters;
    private readonly ClientServiceHandlers _services;
    private readonly QuestHandlers _quests;
    private readonly SocialHandlers _social;
    private readonly WorldHandlers _worldHandlers;
    private readonly CombatHandlers _combat;

    public WorldManager World { get; } = new();
    public GmCommandService Gm { get; }
    public int HandlerCount => _dispatcher.HandlerCount;

    public GameServer(ServerConfig config, OpcodeMap opcodes, GameDataCatalog catalog)
    {
        _config = config;
        _opcodes = opcodes;
        _dispatcher = new PacketDispatcher(opcodes);
        var db = new SqliteDatabase(config.DatabasePath);
        _characters = new SqliteCharacterStore(db);
        var questStore = new SqliteQuestStore(db);
        var settingsStore = new SqliteCharacterSettingsStore(db);
        var services = _services = new ClientServiceHandlers(catalog, questStore);
        var parties = new PartyManager(World);
        var world = _worldHandlers = new WorldHandlers(_characters, World, catalog, services, config.Gameplay, parties, settingsStore);
        var inventoryStore = new SqliteInventoryStore(db);
        var inventory = new InventoryHandlers(inventoryStore, World, world, catalog);
        _quests = new QuestHandlers(world, World, catalog, questStore, inventory, services);
        _social = new SocialHandlers(World, parties, new SqliteFriendStore(db), world);
        Gm = new GmCommandService(World, world, catalog);
        world.AttachGmService(Gm);
        world.AttachInventoryHandlers(inventory);
        world.AttachQuestHandlers(_quests);
        world.AttachSocialHandlers(_social);
        inventory.AttachQuestHandlers(_quests);
        Gm.AttachInventoryHandlers(inventory);
        Gm.AttachSocialHandlers(_social);
        services.AttachSocial(World, _social);

        var combat = _combat = new CombatHandlers(World, world, catalog, settingsStore, parties, _quests);
        world.AttachCombatHandlers(combat);
        combat.RegisterMonsterKilledHook(inventory.OnMonsterKilledAsync);
        combat.RegisterMonsterKilledHook(_quests.OnMonsterKilledAsync);
        _dispatcher.RegisterModule(new SystemHandlers());
        _dispatcher.RegisterModule(services, SessionPhase.InWorld);
        _dispatcher.RegisterModule(new LobbyHandlers(_characters, World, inventoryStore, seedStarterEquipment: catalog.NpcTemplateCount > 10, quests: questStore), SessionPhase.Lobby);
        _dispatcher.RegisterModule(world, SessionPhase.InWorld);
        _dispatcher.RegisterModule(inventory, SessionPhase.InWorld);
        _dispatcher.RegisterModule(combat, SessionPhase.InWorld);
        _dispatcher.RegisterModule(_quests, SessionPhase.InWorld);
        _dispatcher.RegisterModule(_social, SessionPhase.InWorld);
    }

    public ClientSession CreateSession(long id, TcpClient tcp) =>
        new(id, tcp, _opcodes, _config, _characters, World, _dispatcher, OnCharacterLeavingAsync);

    public Task RunSimulationAsync(CancellationToken ct) =>
        _worldHandlers.RunNpcSimulationAsync(_combat.HandleMonsterRetaliationAsync, ct);

    private async Task OnCharacterLeavingAsync(ClientSession session, CancellationToken ct)
    {
        _quests.ClearDialog(session);
        _quests.ClearQuestObjects(session);
        await _worldHandlers.SetCompanionAsync(session, null, CancellationToken.None);
        await _worldHandlers.RemoveInstanceAsync(session.Space);
        await _services.CancelPendingInvitesAsync(session, ct);
        await _social.RemoveDepartingMemberAsync(session, ct);
    }
}
