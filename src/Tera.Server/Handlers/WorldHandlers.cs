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
    private readonly ConcurrentDictionary<ulong, SpawnedNpc> _spawnedNpcs = new();
    private long _nextNpcGameId = 0x0000A000_00000001L;
    private GmCommandService? _gm;
    private InventoryHandlers? _inventoryHandlers;
    private QuestHandlers? _questHandlers;

    public WorldHandlers(ICharacterStore characters, WorldManager world, GameDataCatalog catalog)
    {
        _characters = characters;
        _world = world;
        _catalog = catalog;
    }

    public void AttachGmService(GmCommandService gm) => _gm = gm;
    public void AttachInventoryHandlers(InventoryHandlers inventory) => _inventoryHandlers = inventory;
    public void AttachQuestHandlers(QuestHandlers quests) => _questHandlers = quests;

    public bool TryGetSpawnedNpc(ulong gameId, out NpcTemplateInfo? npc)
    {
        if (_spawnedNpcs.TryGetValue(gameId, out var instance))
        {
            npc = instance.Template;
            return true;
        }
        npc = null;
        return false;
    }

    public bool TryGetSpawnedNpcInstance(ulong gameId, out SpawnedNpc? npc) =>
        _spawnedNpcs.TryGetValue(gameId, out npc);

    public IReadOnlyList<SpawnedNpc> FindCombatTargets(
        int zoneId,
        float x,
        float y,
        float z,
        ulong explicitTarget,
        float maxRange = 350f,
        int maxTargets = 4)
    {
        if (explicitTarget != 0 && _spawnedNpcs.TryGetValue(explicitTarget, out var direct)
            && direct.Alive && direct.IsHostile && direct.ZoneId == zoneId
            && direct.DistanceSqTo(x, y, z) <= 850f * 850f)
        {
            return [direct];
        }

        float maxRangeSq = maxRange * maxRange;
        return _spawnedNpcs.Values
            .Where(n => n.Alive && n.IsHostile && n.ZoneId == zoneId)
            .Select(n => (Npc: n, DistSq: n.DistanceSqTo(x, y, z)))
            .Where(t => t.DistSq <= maxRangeSq)
            .OrderBy(t => t.DistSq)
            .Take(maxTargets)
            .Select(t => t.Npc)
            .ToList();
    }

    public Task RespawnNpcAsync(SpawnedNpc npc, CancellationToken ct)
    {
        npc.Respawn();
        byte[] pkt = BuildSpawnNpcPacket(npc);
        return _world.BroadcastInZoneAsync(npc.ZoneId, pkt, excludeGameId: null, ct);
    }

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
        await session.SendPacketAsync(new SGuardPkPolicyPacket { CanCombat = true }.Encode(), ct);
        await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
        await session.SendPacketAsync(new SPlayerChangeStaminaPacket { Current = 1000, Max = 1000 }.Encode(), ct);
        await session.SendPacketAsync(new SPlayerChangeMpPacket { Current = session.CurrentMp, Max = session.MaxMp, Target = session.GameId, Source = session.GameId }.Encode(), ct);

        var starterSkills = _catalog.GetStarterSkills(session.TemplateId, maxCount: 24)
            .Select(id => new SkillListEntry { Id = id, Active = true })
            .ToList();
        await session.SendPacketAsync(new SSkillListPacket { Skills = starterSkills }.Encode(), ct);
        if (_inventoryHandlers is not null)
            await _inventoryHandlers.SendInventoryAsync(session, ct);
        if (_questHandlers is not null)
            await _questHandlers.SendActiveQuestsAsync(session, ct);

        // Automatically populate nearby official NPCs & monsters from DataCenter spawns
        var nearby = _catalog.GetNearbySpawns(session.CurrentZoneId, session.X, session.Y, radius: 6000f, maxCount: 60);
        foreach (var (sp, tmpl) in nearby)
        {
            await SpawnNpcAtAsync(session, tmpl, sp.X, sp.Y, sp.Z, ct, broadcast: false);
            if (_catalog.GetQuestsForNpc(tmpl.HuntingZoneId, tmpl.TemplateId).Count > 0)
            {
                await session.SendPacketAsync(new SQuestVillagerInfoPacket
                {
                    HuntingZoneId = (uint)tmpl.HuntingZoneId,
                    TemplateId = (uint)tmpl.TemplateId,
                    Status = 2
                }.Encode(), ct, quiet: true);
            }
        }

        Console.WriteLine($"[Session {session.SessionId}] Populated {nearby.Count} official NPC/monster spawn(s) near ({session.X:F0}, {session.Y:F0}) in zone {session.CurrentZoneId}.");

        // Multiplayer visibility: mutually spawn players in the same zone
        var peers = _world.GetSessionsInZone(session.CurrentZoneId, excludeGameId: session.GameId);
        if (peers.Count > 0)
        {
            byte[] mySpawnPkt = BuildSpawnUserPacket(session);
            foreach (var peer in peers)
            {
                await session.SendPacketAsync(BuildSpawnUserPacket(peer), ct, quiet: true);
                try { await peer.SendPacketAsync(mySpawnPkt, ct, quiet: true); } catch { }
            }
            Console.WriteLine($"[Session {session.SessionId}] Synced visibility with {peers.Count} peer player(s) in zone {session.CurrentZoneId}.");
        }

        await session.SendSystemChatAsync($"Welcome to {session.Config.ServerName}! Loaded {starterSkills.Count} skills & {nearby.Count} nearby NPCs. Commands: !velika, !pos, !unstuck, !tp <zone> <x> <y> <z>, !spawn <hz> <tid>", ct);
    }

    [PacketHandler(GameOpcode.C_END_MOVIE)]
    public Task OnEndMovie(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CEndMoviePacket.Decode(packet);
        Console.WriteLine($"[Session {session.SessionId}] Finished/skipped cinematic movie #{req.Movie}.");
        return Task.CompletedTask;
    }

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
        int previousZone = session.CurrentZoneId;
        if (previousZone != zone && session.ActiveCharacter is not null)
        {
            byte[] despawn = new SDespawnUserPacket { GameId = session.GameId, Type = 1 }.Encode();
            await _world.BroadcastInZoneAsync(previousZone, despawn, excludeGameId: session.GameId, ct);
        }

        session.CurrentZoneId = zone;
        session.UpdatePosition(x, y, z, session.Heading);

        if (session.ActiveCharacter is not null)
            _characters.UpdateLocation(session.ActiveCharacter.Id, zone, x, y, z, session.Heading);

        await session.SendPacketAsync(new SLoadTopoPacket(zone, x, y, z).Encode((ushort)GameOpcode.S_LOAD_TOPO), ct);
    }

    private static byte[] BuildSpawnUserPacket(ClientSession peer)
    {
        var ch = peer.ActiveCharacter!;
        byte[] app = new byte[8];
        Array.Copy(ch.Appearance, app, Math.Min(ch.Appearance.Length, 8));

        return new SSpawnUserPacket
        {
            Name = ch.Name,
            Details = ch.Details,
            Shape = ch.Shape,
            ServerId = 1,
            PlayerId = (uint)ch.Id,
            GameId = peer.GameId,
            X = peer.X,
            Y = peer.Y,
            Z = peer.Z,
            Heading = peer.Heading,
            Relation = 1,
            TemplateId = peer.TemplateId,
            Visible = true,
            Alive = peer.Alive,
            Appearance = app,
            Level = peer.Level
        }.Encode();
    }

    public Task SpawnNpcNearPlayerAsync(ClientSession session, NpcTemplateInfo npc, float offsetX, float offsetY, CancellationToken ct) =>
        SpawnNpcAtAsync(session, npc, session.X + offsetX, session.Y + offsetY, session.Z, ct, broadcast: true);

    private async Task SpawnNpcAtAsync(ClientSession session, NpcTemplateInfo npc, float x, float y, float z, CancellationToken ct, bool broadcast)
    {
        ulong npcGameId = (ulong)Interlocked.Increment(ref _nextNpcGameId);
        var instance = new SpawnedNpc(npcGameId, session.CurrentZoneId, npc, x, y, z, session.Heading);
        _spawnedNpcs[npcGameId] = instance;

        byte[] pkt = BuildSpawnNpcPacket(instance);

        if (broadcast)
            await _world.BroadcastInZoneAsync(session.CurrentZoneId, pkt, excludeGameId: null, ct);
        else
            await session.SendPacketAsync(pkt, ct, quiet: true);
    }

    private byte[] BuildSpawnNpcPacket(SpawnedNpc instance)
    {
        var npc = instance.Template;
        bool hasQuest = _catalog.GetQuestsForNpc(npc.HuntingZoneId, npc.TemplateId).Count > 0;

        return new SSpawnNpcPacket
        {
            GameId = instance.GameId,
            Level = npc.Level,
            MaxHp = instance.MaxHp,
            X = instance.X,
            Y = instance.Y,
            Z = instance.Z,
            Heading = instance.Heading,
            Relation = npc.IsVillager ? 12 : 10,
            TemplateId = (uint)npc.TemplateId,
            HuntingZoneId = (ushort)npc.HuntingZoneId,
            ShapeId = npc.ShapeId,
            HpLevel = instance.ComputeHpLevel(),
            QuestInfo = hasQuest ? (short)2 : (short)0,
            Visible = true,
            Villager = npc.IsVillager,
            Aggressive = !npc.IsVillager
        }.Encode();
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();
}
