// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Protocol.Packets;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed partial class WorldHandlers
{
    private readonly ICharacterStore _characters;
    private readonly WorldManager _world;
    private readonly GameDataCatalog _catalog;
    private readonly ConcurrentDictionary<ulong, NpcTemplateInfo> _spawnedNpcs = new();
    private long _nextNpcGameId = 0x0000A000_00000001L;
    private GmCommandService? _gm;

    public WorldHandlers(ICharacterStore characters, WorldManager world, GameDataCatalog catalog)
    {
        _characters = characters;
        _world = world;
        _catalog = catalog;
    }

    public void AttachGmService(GmCommandService gm) => _gm = gm;

    public bool TryGetSpawnedNpc(ulong gameId, out NpcTemplateInfo? npc) =>
        _spawnedNpcs.TryGetValue(gameId, out npc);

    [PacketHandler(GameOpcode.C_LOAD_TOPO_FIN)]
    public async Task OnLoadTopoFin(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        _world.Join(session.GameId, session);
        Console.WriteLine($"[Session {session.SessionId}] Spawning '{session.ActiveCharacter.Name}' in zone {session.CurrentZoneId} at ({session.X:F1}, {session.Y:F1}, {session.Z:F1})");

        await session.SendPacketAsync(new SSpawnMePacket(session.GameId, session.X, session.Y, session.Z, session.Heading).Encode((ushort)GameOpcode.S_SPAWN_ME), ct);
        await session.SendPacketAsync(new SCurrentChannelPacket(session.CurrentZoneId).Encode((ushort)GameOpcode.S_CURRENT_CHANNEL), ct);
        await session.SendPacketAsync(new SServerTimePacket { Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }.Encode(), ct);
        await session.SendPacketAsync(new SGuardPkPolicyPacket { CanCombat = false }.Encode(), ct);
        await session.SendPacketAsync(new SPlayerStatUpdatePacket
        {
            Level = (short)session.ActiveCharacter.Level,
            Hp = 5000,
            MaxHp = 5000,
            Mp = 2000,
            MaxMp = 2000,
            Stamina = 120,
            MaxStamina = 120,
            Resolve = 1000,
            MaxResolve = 1000
        }.Encode(), ct);
        await session.SendPacketAsync(new SPlayerChangeStaminaPacket { Current = 1000, Max = 1000 }.Encode(), ct);
        await session.SendPacketAsync(new SPlayerChangeMpPacket { Current = 2000, Max = 2000, Target = session.GameId, Source = session.GameId }.Encode(), ct);

        var starterSkills = _catalog.GetStarterSkills(session.TemplateId, maxCount: 24)
            .Select(id => new SkillListEntry { Id = id, Active = true })
            .ToList();
        await session.SendPacketAsync(new SSkillListPacket { Skills = starterSkills }.Encode(), ct);
        await SendInventoryAsync(session, ct);

        // Automatically populate nearby official NPCs & monsters from DataCenter spawns
        var nearby = _catalog.GetNearbySpawns(session.CurrentZoneId, session.X, session.Y, radius: 6000f, maxCount: 60);
        foreach (var (sp, tmpl) in nearby)
        {
            await SpawnNpcAtAsync(session, tmpl, sp.X, sp.Y, sp.Z, ct, broadcast: false);
        }

        Console.WriteLine($"[Session {session.SessionId}] Populated {nearby.Count} official NPC/monster spawn(s) near ({session.X:F0}, {session.Y:F0}) in zone {session.CurrentZoneId}.");
        await session.SendSystemChatAsync($"Welcome to {session.Config.ServerName}! Loaded {starterSkills.Count} skills & {nearby.Count} nearby NPCs. Commands: !velika, !pos, !unstuck, !tp <zone> <x> <y> <z>, !spawn <hz> <tid>", ct);
    }

    [PacketHandler(GameOpcode.C_SHOW_ITEMLIST)]
    public Task OnShowItemList(ClientSession session, byte[] packet, CancellationToken ct) =>
        SendInventoryAsync(session, ct);

    [PacketHandler(GameOpcode.C_PLAYER_LOCATION, quiet: true)]
    public async Task OnPlayerLocation(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        var loc = CPlayerLocationPacket.Decode(packet);
        session.UpdatePosition(loc.X, loc.Y, loc.Z, loc.Heading);

        byte[] wire = new SUserLocationPacket(
            session.GameId, loc.X, loc.Y, loc.Z, loc.Heading, loc.LookDirection,
            Speed: 150, loc.DestX, loc.DestY, loc.DestZ, loc.MoveType, loc.InShuttle != 0)
            .Encode((ushort)GameOpcode.S_USER_LOCATION);

        await _world.BroadcastInZoneAsync(session.CurrentZoneId, wire, excludeGameId: session.GameId, ct);
    }

    [PacketHandler(GameOpcode.C_CHAT)]
    public async Task OnChat(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        var chat = CChatPacket.Decode(packet);
        string plain = HtmlTagRegex().Replace(chat.Message, string.Empty).Trim();
        Console.WriteLine($"[Session {session.SessionId}] Chat ({session.ActiveCharacter.Name}, ch={chat.Channel}): {plain}");

        if (plain.StartsWith('!') || plain.StartsWith('/'))
        {
            if (_gm is not null)
            {
                string result = await _gm.ExecuteAsync(session, plain, ct);
                await session.SendSystemChatAsync(result, ct);
            }
            return;
        }

        byte[] wire = new SChatPacket(chat.Channel, session.GameId, session.ActiveCharacter.Name, chat.Message)
            .Encode((ushort)GameOpcode.S_CHAT);
        await _world.BroadcastInZoneAsync(session.CurrentZoneId, wire, excludeGameId: null, ct);
    }

    public async Task TeleportAsync(ClientSession session, int zone, float x, float y, float z, CancellationToken ct)
    {
        session.CurrentZoneId = zone;
        session.UpdatePosition(x, y, z, session.Heading);

        if (session.ActiveCharacter is not null)
            _characters.UpdateLocation(session.ActiveCharacter.Id, zone, x, y, z, session.Heading);

        await session.SendPacketAsync(new SLoadTopoPacket(zone, x, y, z).Encode((ushort)GameOpcode.S_LOAD_TOPO), ct);
    }

    public Task SpawnNpcNearPlayerAsync(ClientSession session, NpcTemplateInfo npc, float offsetX, float offsetY, CancellationToken ct) =>
        SpawnNpcAtAsync(session, npc, session.X + offsetX, session.Y + offsetY, session.Z, ct, broadcast: true);

    private async Task SpawnNpcAtAsync(ClientSession session, NpcTemplateInfo npc, float x, float y, float z, CancellationToken ct, bool broadcast)
    {
        ulong npcGameId = (ulong)Interlocked.Increment(ref _nextNpcGameId);
        _spawnedNpcs[npcGameId] = npc;

        bool hasQuest = _catalog.GetQuestsForNpc(npc.HuntingZoneId, npc.TemplateId).Count > 0;

        byte[] pkt = new SSpawnNpcPacket
        {
            GameId = npcGameId,
            Level = npc.Level,
            MaxHp = npc.MaxHp,
            X = x,
            Y = y,
            Z = z,
            Heading = session.Heading,
            Relation = npc.IsVillager ? 12 : 10,
            TemplateId = (uint)npc.TemplateId,
            HuntingZoneId = (ushort)npc.HuntingZoneId,
            ShapeId = npc.ShapeId,
            QuestInfo = hasQuest ? (short)2 : (short)0,
            Visible = true,
            Villager = npc.IsVillager,
            Aggressive = !npc.IsVillager
        }.Encode();

        if (broadcast)
            await _world.BroadcastInZoneAsync(session.CurrentZoneId, pkt, excludeGameId: null, ct);
        else
            await session.SendPacketAsync(pkt, ct, quiet: true);
    }

    private static Task SendInventoryAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return Task.CompletedTask;

        return session.SendPacketAsync(new SItemlistPacket
        {
            GameId = session.GameId,
            Container = 0,
            Pocket = 0,
            NumPockets = 1,
            Size = 72,
            Money = 100000,
            First = true,
            More = false,
            LastInBatch = true,
            Open = true,
            Requested = true
        }.Encode(), ct);
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();
}
