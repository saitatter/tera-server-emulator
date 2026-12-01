// SPDX-License-Identifier: AGPL-3.0-only

using Tera.DataCenter;
using Tera.Protocol;
using Tera.Protocol.Generated;

namespace Tera.Server.Handlers;

public sealed partial class WorldHandlers
{
    private async Task SendToNpcViewersAsync(SpawnedNpc npc, IReadOnlyList<byte[]> packets, CancellationToken ct, bool despawn = false)
    {
        var viewers = _world.GetZone(npc.Space).Where(p => p.Session.VisibleNpcIds.Contains(npc.GameId)).ToArray();
        if (despawn)
            foreach (var viewer in viewers)
            {
                viewer.Session.VisibleNpcIds.Remove(npc.GameId);
                viewer.Session.VisibleQuestMarkers.Remove(npc.GameId);
            }

        await Task.WhenAll(viewers.Select(async viewer =>
        {
            foreach (var packet in packets)
                await _world.SendToPresenceAsync(viewer, packet, ct, quiet: true);
        }));
    }

    private async Task<int> EnterNpcVisibilityAsync(ClientSession session, CancellationToken ct)
    {
        await _npcUpdates.WaitAsync(ct);
        try
        {
            session.VisibleNpcIds.Clear();
            session.VisibleQuestMarkers.Clear();
            int spawned = await SyncNearbyNpcsAsync(session, session.Space,
                packet => session.SendPacketAsync(packet, ct, quiet: true));
            await _world.PublishAsync(session, BuildSpawnUserPacket, ct);
            return spawned;
        }
        finally
        {
            _npcUpdates.Release();
        }
    }

    internal async Task RefreshQuestMarkersAsync(ClientSession session, CancellationToken ct)
    {
        await _npcUpdates.WaitAsync(ct);
        try
        {
            if (_hooks.GetNpcQuestMarkers is null || _world.FindPresence(session.GameId) is not { } presence)
                return;

            await SyncNearbyNpcsAsync(presence, ct);
            var npcs = session.VisibleNpcIds.Select(_spatial.FindNpc).OfType<SpawnedNpc>().ToArray();
            var markers = _hooks.GetNpcQuestMarkers(session, npcs);
            foreach (var npc in npcs)
            {
                short marker = npc.IsCompanion ? (short)0
                    : markers.GetValueOrDefault(new QuestNpc(npc.Template.HuntingZoneId, npc.Template.TemplateId));
                await UpdateQuestMarkerAsync(session, npc, marker,
                    packet => _world.SendToPresenceAsync(presence, packet, ct, quiet: true));
            }
        }
        finally
        {
            _npcUpdates.Release();
        }
    }

    private async Task RefreshNpcVisibilityAsync(ClientSession session, CancellationToken ct)
    {
        await _npcUpdates.WaitAsync(ct);
        try
        {
            float dx = session.X - session.LastAoiX, dy = session.Y - session.LastAoiY;
            if (dx * dx + dy * dy >= 400f * 400f && _world.FindPresence(session.GameId) is { } presence)
                await SyncNearbyNpcsAsync(presence, ct);
        }
        finally
        {
            _npcUpdates.Release();
        }
    }

    public async Task SpawnNpcNearPlayerAsync(ClientSession session, NpcTemplateInfo npc, float offsetX, float offsetY, CancellationToken ct)
    {
        await _npcUpdates.WaitAsync(ct);
        try
        {
            _spatial.AddNpc(session.Space, npc, session.X + offsetX, session.Y + offsetY, session.Z, session.Heading);
            await RefreshZoneNpcsAsync(session.Space, ct);
        }
        finally
        {
            _npcUpdates.Release();
        }
    }

    internal async Task EnsureQuestTargetsSpawnedAsync(
        ClientSession session,
        IReadOnlyList<QuestSpawnRequest> requests,
        CancellationToken ct)
    {
        if (requests.Count == 0)
            return;

        bool spawnedAny = false;
        await _npcUpdates.WaitAsync(ct);
        try
        {
            WorldSpace space = session.Space;
            int zoneId = space.ZoneId;
            foreach (var req in requests)
            {
                if (!_catalog.TryGetNpc(req.Npc.HuntingZoneId, req.Npc.TemplateId, out var template) || template is null)
                    continue;

                if (req.PreferredPosition is { } pos && pos.ZoneId != zoneId)
                    continue;
                if (space.IsPrivate && _catalog.IsEncounterTemplate(zoneId, req.Npc))
                    continue;

                // Never duplicate NPCs/monsters that already have static DataCenter spawns in this zone.
                if (_catalog.GetSpawnsForNpc(req.Npc).Any(sp => sp.ContinentId == zoneId))
                    continue;

                float anchorX = req.PreferredPosition?.X ?? session.X;
                float anchorY = req.PreferredPosition?.Y ?? session.Y;
                float anchorZ = req.PreferredPosition?.Z ?? session.Z;

                const float checkRadius = 1400f;
                int existing = _spatial.QueryNearby(space, anchorX, anchorY, checkRadius, maxCount: int.MaxValue)
                    .Count(n => n.Alive
                        && n.Template.HuntingZoneId == template.HuntingZoneId
                        && n.Template.TemplateId == template.TemplateId);

                int needed = Math.Clamp(req.DesiredCount, 1, 5) - existing;
                if (needed <= 0)
                    continue;

                for (int i = 0; i < needed; i++)
                {
                    float offsetX = 0f;
                    float offsetY = 0f;
                    if (needed > 1 || existing > 0)
                    {
                        float angle = (existing + i) * 2.3999632f;
                        float dist = template.IsVillager ? 60f : 140f + ((existing + i) % 3) * 80f;
                        offsetX = MathF.Cos(angle) * dist;
                        offsetY = MathF.Sin(angle) * dist;
                    }
                    else if (req.PreferredPosition is null)
                    {
                        offsetX = 160f;
                    }

                    _spatial.AddNpc(space, template, anchorX + offsetX, anchorY + offsetY, anchorZ, session.Heading);
                    spawnedAny = true;
                }

                Console.WriteLine($"[Session {session.SessionId}] Dynamically spawned {needed}x quest target {template.HuntingZoneId}:{template.TemplateId} ('{template.Name}') in zone {zoneId} near ({anchorX:F0}, {anchorY:F0}, {anchorZ:F0}).");
            }

            if (spawnedAny)
                await RefreshZoneNpcsAsync(space, ct);
        }
        finally
        {
            _npcUpdates.Release();
        }
    }

    private Task RefreshZoneNpcsAsync(WorldSpace space, CancellationToken ct) =>
        Task.WhenAll(_world.GetZone(space).Select(presence => SyncNearbyNpcsAsync(presence, ct)));

    private Task<int> SyncNearbyNpcsAsync(WorldManager.Presence presence, CancellationToken ct) =>
        SyncNearbyNpcsAsync(presence.Session, presence.Space, packet => _world.SendToPresenceAsync(presence, packet, ct, quiet: true));

    private async Task<int> SyncNearbyNpcsAsync(ClientSession session, WorldSpace space, Func<byte[], Task> send)
    {
        session.LastAoiX = session.X;
        session.LastAoiY = session.Y;
        var isVisible = _hooks.CreateNpcVisibilityFilter?.Invoke(session);
        var nearby = _spatial.QueryNearby(space, session.LastAoiX, session.LastAoiY, radius: 5500f, maxCount: 65);
        if (isVisible is not null)
            nearby = nearby.Where(isVisible).ToArray();
        var desired = nearby.Select(npc => npc.GameId).ToHashSet();
        foreach (ulong gameId in session.VisibleNpcIds.Where(id => !desired.Contains(id)).ToArray())
        {
            session.VisibleNpcIds.Remove(gameId);
            session.VisibleQuestMarkers.Remove(gameId);
            await send(new SDespawnNpcPacket { GameId = gameId }.Encode());
        }

        int added = 0;
        var questVillagers = new List<WorldQuestVillagerEntry>();
        var changed = nearby.Where(npc => !session.VisibleNpcIds.Contains(npc.GameId)).ToArray();
        var markers = changed.Length == 0 ? null : _hooks.GetNpcQuestMarkers?.Invoke(session, changed);
        foreach (var npc in changed)
        {
            if (!session.VisibleNpcIds.Add(npc.GameId))
                continue;

            short marker = npc.IsCompanion ? (short)0
                : markers?.GetValueOrDefault(new QuestNpc(npc.Template.HuntingZoneId, npc.Template.TemplateId)) ?? 0;
            await send(BuildSpawnNpcPacket(npc, marker));
            added++;
            if (marker != 0)
            {
                await UpdateQuestMarkerAsync(session, npc, marker, send);
                questVillagers.Add(new WorldQuestVillagerEntry
                {
                    Template = npc.Template.TemplateId, HuntingZone = npc.Template.HuntingZoneId,
                    X = npc.X, Y = npc.Y, Z = npc.Z, Zone = space.ZoneId
                });
            }
        }

        if (questVillagers.Count > 0)
            await send(new SWorldQuestVillagerInfoPacket { Npcs = questVillagers }.Encode());
        return added;
    }

    private static Task UpdateQuestMarkerAsync(ClientSession session, SpawnedNpc npc, short marker, Func<byte[], Task> send)
    {
        ulong gameId = npc.GameId;
        if (session.VisibleQuestMarkers.GetValueOrDefault(gameId) == marker)
            return Task.CompletedTask;

        if (marker == 0)
            session.VisibleQuestMarkers.Remove(gameId);
        else
            session.VisibleQuestMarkers[gameId] = marker;

        Console.WriteLine($"[Session {session.SessionId}] Quest marker {marker} for NPC {npc.Template.HuntingZoneId}:{npc.Template.TemplateId}.");
        return send(new SQuestVillagerInfoPacket { GameId = gameId, Marker = marker }.Encode());
    }

    private static byte[] BuildSpawnNpcPacket(SpawnedNpc npc, short marker) => new SSpawnNpcPacket
    {
        GameId = npc.GameId, Level = npc.Template.Level, MaxHp = npc.MaxHp,
        X = npc.X, Y = npc.Y, Z = npc.Z, Heading = npc.Heading,
        TemplateId = (uint)npc.Template.TemplateId, HuntingZoneId = (ushort)npc.Template.HuntingZoneId,
        ShapeId = npc.Template.ShapeId, HpLevel = npc.ComputeHpLevel(), QuestInfo = marker,
        Relation = npc.CanBeAttacked ? 10 : 12, Villager = !npc.CanBeAttacked,
        Aggressive = npc.IsHostile && npc.AggroRadius > 0f, Target = npc.ObservedTargetGameId,
        Status = npc.Status, RunSpeed = NpcRunSpeed
    }.Encode();
}
