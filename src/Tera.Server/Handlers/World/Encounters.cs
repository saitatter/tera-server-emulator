// SPDX-License-Identifier: AGPL-3.0-only

using Tera.DataCenter;

namespace Tera.Server.Handlers;

public sealed partial class WorldHandlers
{
    private sealed class EncounterPhase(long startedAt, IEnumerable<QuestEncounterSpawn> spawns)
    {
        public Queue<QuestEncounterSpawn> Pending { get; } = new(spawns.OrderBy(spawn => spawn.DelayMs));
        public List<SpawnedNpc> Spawned { get; } = [];
        public long StartedAt { get; } = startedAt;
    }

    private readonly Dictionary<WorldSpace, Dictionary<(int QuestId, int TaskId), EncounterPhase>> _encounterPhases = [];

    internal async Task SyncEncounterPhasesAsync(ClientSession session,
        IReadOnlyDictionary<(int QuestId, int TaskId), QuestEncounterSpawn[]> active, CancellationToken ct)
    {
        WorldSpace space = session.Space;
        if (!space.IsPrivate)
            return;

        await _npcUpdates.WaitAsync(ct);
        try
        {
            if (!_encounterPhases.TryGetValue(space, out var phases))
            {
                if (active.Count == 0)
                    return;
                _encounterPhases[space] = phases = [];
            }

            bool changed = false;
            foreach (var key in phases.Keys.Where(key => !active.ContainsKey(key)).ToArray())
            {
                foreach (var npc in phases[key].Spawned)
                {
                    ulong previousTarget = npc.AggroTargetGameId;
                    _activeNpcs.Remove(npc);
                    _spatial.RemoveNpc(npc);
                    await SyncNpcAggroTargetAsync(npc, previousTarget, ct);
                    changed = true;
                }
                phases.Remove(key);
            }

            long now = Environment.TickCount64;
            foreach (var (key, spawns) in active)
            {
                if (!phases.ContainsKey(key))
                    phases.Add(key, new EncounterPhase(now, spawns.Where(spawn => spawn.Position.ZoneId == space.ZoneId)));
            }
            if (phases.Count == 0)
                _encounterPhases.Remove(space);
            if (SpawnDueEncounterNpcs(space, phases.Values, now) || changed)
                await RefreshZoneNpcsAsync(space, ct);
        }
        finally
        {
            _npcUpdates.Release();
        }
    }

    private void TickEncounterPhases(long now, HashSet<WorldSpace> changedZones)
    {
        foreach (var (space, phases) in _encounterPhases)
        {
            if (SpawnDueEncounterNpcs(space, phases.Values, now))
                changedZones.Add(space);
        }
    }

    private bool SpawnDueEncounterNpcs(WorldSpace space, IEnumerable<EncounterPhase> phases, long now)
    {
        bool changed = false;
        foreach (var phase in phases)
        {
            while (phase.Pending.TryPeek(out var spawn) && now - phase.StartedAt >= spawn.DelayMs)
            {
                phase.Pending.Dequeue();
                var position = spawn.Position;
                if (!_catalog.TryGetNpc(spawn.Npc.HuntingZoneId, spawn.Npc.TemplateId, out var template)
                    || template is not { ShapeId: > 0 } || !ClientSession.IsWorldPosition(position.X, position.Y, position.Z))
                    continue;

                var npc = _spatial.AddNpc(space, template, position.X, position.Y, position.Z, spawn.Heading);
                npc.IsEncounterNpc = true;
                npc.IsEncounterBoss = spawn.Boss;
                phase.Spawned.Add(npc);
                changed = true;
            }
        }
        return changed;
    }
}
