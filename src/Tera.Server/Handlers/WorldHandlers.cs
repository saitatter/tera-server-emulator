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
    private readonly ZoneSpatialIndex _spatial;
    private long _nextBonfireGameId = 0x0000B000_00000001L;
    private GmCommandService? _gm;
    private InventoryHandlers? _inventoryHandlers;
    private QuestHandlers? _questHandlers;

    public WorldHandlers(ICharacterStore characters, WorldManager world, GameDataCatalog catalog)
    {
        _characters = characters;
        _world = world;
        _catalog = catalog;
        _spatial = new ZoneSpatialIndex(catalog);
    }

    public void AttachGmService(GmCommandService gm) => _gm = gm;
    public void AttachInventoryHandlers(InventoryHandlers inventory) => _inventoryHandlers = inventory;
    public void AttachQuestHandlers(QuestHandlers quests) => _questHandlers = quests;

    public bool TryGetSpawnedNpc(ulong gameId, out NpcTemplateInfo? npc)
    {
        if (_spatial.TryGetNpc(gameId, out var instance) && instance is not null)
        {
            npc = instance.Template;
            return true;
        }
        npc = null;
        return false;
    }

    public bool TryGetSpawnedNpcInstance(ulong gameId, out SpawnedNpc? npc) =>
        _spatial.TryGetNpc(gameId, out npc);

    public IReadOnlyList<SpawnedNpc> FindCombatTargets(
        int zoneId,
        float x,
        float y,
        float z,
        ulong explicitTarget,
        float maxRange = 380f,
        int maxTargets = 4) =>
        _spatial.FindCombatTargets(zoneId, x, y, z, explicitTarget, maxRange, maxTargets);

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

        // Reset per-zone AOI visibility cache and stream nearby official NPCs/monsters
        session.VisibleNpcIds.Clear();
        session.LastAoiX = float.NaN;
        session.LastAoiY = float.NaN;
        int spawnedCount = await SyncNearbyNpcsAsync(session, ct);

        Console.WriteLine($"[Session {session.SessionId}] Populated {spawnedCount} official NPC/monster spawn(s) near ({session.X:F0}, {session.Y:F0}) in zone {session.CurrentZoneId}.");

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

        await session.SendSystemChatAsync($"Welcome to {session.Config.ServerName}! Loaded {starterSkills.Count} skills & {spawnedCount} nearby NPCs. Commands: !velika, !mount, !campfire, !pos, !unstuck, !tp, !spawn", ct);
    }

    [PacketHandler(GameOpcode.C_END_MOVIE)]
    public Task OnEndMovie(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CEndMoviePacket.Decode(packet);
        Console.WriteLine($"[Session {session.SessionId}] Finished/skipped cinematic movie #{req.Movie}.");
        return Task.CompletedTask;
    }

    [PacketHandler(GameOpcode.C_UNMOUNT_VEHICLE)]
    public Task OnUnmountVehicle(ClientSession session, byte[] packet, CancellationToken ct) =>
        UnmountAsync(session, ct);

    [PacketHandler(GameOpcode.C_PLAYER_LOCATION, quiet: true)]
    public async Task OnPlayerLocation(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        var loc = CPlayerLocationPacket.Decode(packet);
        session.UpdatePosition(loc.X, loc.Y, loc.Z, loc.Heading);

        byte[] wire = new SUserLocationPacket(
            session.GameId, loc.X, loc.Y, loc.Z, loc.Heading, loc.LookDirection,
            Speed: session.MountId != 0 ? (short)280 : (short)150,
            loc.DestX, loc.DestY, loc.DestZ, loc.MoveType, loc.InShuttle != 0)
            .Encode((ushort)GameOpcode.S_USER_LOCATION);

        await _world.BroadcastInZoneAsync(session.CurrentZoneId, wire, excludeGameId: session.GameId, ct);

        // Dynamic AOI streaming every ~400 units moved
        float dx = session.X - session.LastAoiX;
        float dy = session.Y - session.LastAoiY;
        if (float.IsNaN(session.LastAoiX) || dx * dx + dy * dy >= 400f * 400f)
        {
            await SyncNearbyNpcsAsync(session, ct);
        }
    }

    public async Task MountAsync(ClientSession session, uint mountId, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        if (mountId == 0)
        {
            await UnmountAsync(session, ct);
            return;
        }

        session.MountId = mountId;
        byte[] pkt = new SMountVehiclePacket { GameId = session.GameId, Id = mountId, Skill = 0 }.Encode();
        await _world.BroadcastInZoneAsync(session.CurrentZoneId, pkt, excludeGameId: null, ct);
        await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
    }

    public async Task UnmountAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || session.MountId == 0)
            return;

        session.MountId = 0;
        byte[] pkt = new SUnmountVehiclePacket { GameId = session.GameId, Skill = 0 }.Encode();
        await _world.BroadcastInZoneAsync(session.CurrentZoneId, pkt, excludeGameId: null, ct);
        await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
    }

    public async Task ApplyAbnormalityAsync(ClientSession session, uint abnormalityId, long durationMs, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        byte[] begin = new SAbnormalityBeginPacket
        {
            Target = session.GameId,
            Source = session.GameId,
            Id = abnormalityId,
            Duration = durationMs,
            Stacks = 1
        }.Encode();
        await _world.BroadcastInZoneAsync(session.CurrentZoneId, begin, excludeGameId: null, ct);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay((int)Math.Clamp(durationMs, 1000, 600_000), CancellationToken.None);
                byte[] end = new SAbnormalityEndPacket { Target = session.GameId, Id = abnormalityId }.Encode();
                await _world.BroadcastInZoneAsync(session.CurrentZoneId, end, excludeGameId: null, CancellationToken.None);
            }
            catch
            {
                // Ignore during shutdown
            }
        });
    }

    public async Task SpawnCampfireAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        ulong fireId = (ulong)Interlocked.Increment(ref _nextBonfireGameId);
        int zoneId = session.CurrentZoneId;
        byte[] spawn = new SSpawnBonfirePacket
        {
            GameId = fireId,
            Id = 600,
            X = session.X + 45f,
            Y = session.Y,
            Z = session.Z,
            Status = 1
        }.Encode();
        await _world.BroadcastInZoneAsync(zoneId, spawn, excludeGameId: null, ct);

        // Apply campfire warmth buff & restore HP/MP
        session.Heal(hpAmount: session.MaxHp / 2, mpAmount: session.MaxMp / 2);
        await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
        await ApplyAbnormalityAsync(session, abnormalityId: 4000, durationMs: 60_000, ct);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(60), CancellationToken.None);
                byte[] despawn = new SDespawnBonfirePacket { GameId = fireId }.Encode();
                await _world.BroadcastInZoneAsync(zoneId, despawn, excludeGameId: null, CancellationToken.None);
            }
            catch
            {
                // Ignore during shutdown
            }
        });
    }

    private async Task<int> SyncNearbyNpcsAsync(ClientSession session, CancellationToken ct)
    {
        session.LastAoiX = session.X;
        session.LastAoiY = session.Y;

        var nearby = _spatial.QueryNearby(session.CurrentZoneId, session.X, session.Y, radius: 5500f, maxCount: 65);
        var desiredIds = new HashSet<ulong>(nearby.Count);
        var questVillagers = new List<WorldQuestVillagerEntry>();
        int newlySpawned = 0;

        foreach (var npc in nearby)
        {
            desiredIds.Add(npc.GameId);
            if (session.VisibleNpcIds.Add(npc.GameId))
            {
                await session.SendPacketAsync(BuildSpawnNpcPacket(npc), ct, quiet: true);
                if (_catalog.GetQuestsForNpc(npc.Template.HuntingZoneId, npc.Template.TemplateId).Count > 0)
                {
                    questVillagers.Add(new WorldQuestVillagerEntry
                    {
                        Template = npc.Template.TemplateId,
                        HuntingZone = npc.Template.HuntingZoneId,
                        X = npc.X,
                        Y = npc.Y,
                        Z = npc.Z,
                        Zone = session.CurrentZoneId
                    });
                }
                newlySpawned++;
            }
        }

        if (questVillagers.Count > 0)
        {
            await session.SendPacketAsync(new SWorldQuestVillagerInfoPacket
            {
                Npcs = questVillagers
            }.Encode(), ct, quiet: true);
        }

        // Despawn out-of-range NPCs
        var toRemove = session.VisibleNpcIds.Where(id => !desiredIds.Contains(id)).ToList();
        foreach (ulong oldId in toRemove)
        {
            session.VisibleNpcIds.Remove(oldId);
            await session.SendPacketAsync(new SDespawnNpcPacket { GameId = oldId, Type = 1 }.Encode(), ct, quiet: true);
        }

        return newlySpawned;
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
        var instance = _spatial.AddDynamicNpc(session.CurrentZoneId, npc, x, y, z, session.Heading);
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
