// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Sockets;
using Tera.DataCenter;

namespace Tera.Server.Handlers;

public sealed partial class WorldHandlers
{
    internal async Task ApplyWorkOutcomeAsync(ClientSession session, int templateId, QuestPosition origin, WorkOutcome outcome,
        CancellationToken ct)
    {
        if (outcome.Spawns.Length > 0)
            await SpawnWorkNpcsAsync(session, templateId, origin, outcome.Spawns, ct);

        foreach (var abnormality in outcome.Abnormalities)
        {
            foreach (var target in _world.GetZone(session.Space))
            {
                if (!IsInWorkRadius(target.Session, origin, abnormality.Radius))
                    continue;
                if (target.Session == session)
                    await ApplyAbnormalityByIdAsync(session, abnormality.Id, ct);
                else
                    _ = ApplyWorkAbnormalityToPeerAsync(target, origin, abnormality, ct);
            }
        }
    }

    private async Task SpawnWorkNpcsAsync(ClientSession session, int templateId, QuestPosition origin, WorkNpcSpawn[] spawns,
        CancellationToken ct)
    {
        var space = session.Space;
        await _npcUpdates.WaitAsync(ct);
        try
        {
            bool added = false;
            foreach (var spawn in spawns)
            {
                if (!_catalog.TryGetNpc(spawn.Npc.HuntingZoneId, spawn.Npc.TemplateId, out var template) || template is null)
                    continue;
                int existing = _spatial.QueryNearby(space, origin.X, origin.Y, 1600f, maxCount: int.MaxValue)
                    .Count(npc => npc.Alive && npc.Template == template && npc.WorkOrigin == (templateId, origin));
                for (int i = existing; i < spawn.Count; i++)
                {
                    if (FindWorkSpawnPosition(origin, spawn) is not { } position)
                        break;
                    var npc = _spatial.AddNpc(space, template, position.X, position.Y, position.Z, session.Heading);
                    npc.WorkOrigin = (templateId, origin);
                    npc.IsEncounterNpc = true;
                    added = true;
                }
            }
            if (added)
                await RefreshZoneNpcsAsync(space, ct);
        }
        finally
        {
            _npcUpdates.Release();
        }
    }

    private QuestPosition? FindWorkSpawnPosition(QuestPosition origin, WorkNpcSpawn spawn)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            float angle = Random.Shared.NextSingle() * MathF.Tau;
            float distance = spawn.MinDistance + Random.Shared.NextSingle() * (spawn.MaxDistance - spawn.MinDistance);
            float x = origin.X + MathF.Cos(angle) * distance;
            float y = origin.Y + MathF.Sin(angle) * distance;
            if (ClientSession.IsWorldPosition(x, y, origin.Z)
                && _navigation.CanTravelDirectly(origin.ZoneId, new(origin.X, origin.Y), new(x, y)))
                return origin with { X = x, Y = y };
        }
        return null;
    }

    private async Task ApplyWorkAbnormalityToPeerAsync(WorldManager.Presence target, QuestPosition origin,
        WorkAreaAbnormality abnormality, CancellationToken ct)
    {
        try
        {
            await target.Session.RunInWorldAsync(target.ZoneVisit, async () =>
            {
                if (!IsInWorkRadius(target.Session, origin, abnormality.Radius))
                    return false;
                await ApplyAbnormalityByIdAsync(target.Session, abnormality.Id, ct);
                return true;
            }, false, ct);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private static bool IsInWorkRadius(ClientSession session, QuestPosition origin, float radius)
    {
        float dx = session.X - origin.X, dy = session.Y - origin.Y;
        return session.Alive && session.CurrentZoneId == origin.ZoneId && dx * dx + dy * dy <= radius * radius;
    }
}
