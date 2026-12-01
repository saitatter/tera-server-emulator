// SPDX-License-Identifier: AGPL-3.0-only

using Tera.DataCenter;

namespace Tera.Server;

internal sealed class ZoneSpatialIndex(GameDataCatalog catalog, GameplayRules rules)
{
    private const float CellSize = 2000f;
    private readonly object _lock = new();
    private readonly Dictionary<WorldSpace, Dictionary<(int X, int Y), HashSet<SpawnedNpc>>> _zones = new();
    private readonly Dictionary<ulong, SpawnedNpc> _byGameId = new();
    private ulong _nextGameId = 0x0000A000_00000001UL;

    private static (int X, int Y) ToCell(float x, float y) =>
        ((int)MathF.Floor(x / CellSize), (int)MathF.Floor(y / CellSize));

    public SpawnedNpc? FindNpc(ulong gameId)
    {
        lock (_lock)
            return _byGameId.GetValueOrDefault(gameId);
    }

    public SpawnedNpc AddNpc(WorldSpace space, NpcTemplateInfo template, float x, float y, float z, short heading)
    {
        lock (_lock)
        {
            var cells = GetZone(space);
            return AddNpc(cells, space, template, x, y, z, heading);
        }
    }

    public void RemoveInstance(WorldSpace space)
    {
        lock (_lock)
        {
            if (!space.IsPrivate || !_zones.Remove(space, out var cells))
                return;
            foreach (var npc in cells.Values.SelectMany(cell => cell))
            {
                _byGameId.Remove(npc.GameId);
                npc.Retire();
            }
        }
    }

    public void RemoveNpc(SpawnedNpc npc)
    {
        lock (_lock)
        {
            if (!_byGameId.Remove(npc.GameId))
                return;
            var cells = _zones[npc.Space];
            var position = ToCell(npc.X, npc.Y);
            var bucket = cells[position];
            bucket.Remove(npc);
            if (bucket.Count == 0)
                cells.Remove(position);
            npc.Retire();
        }
    }

    public void Move(SpawnedNpc npc, float x, float y, float z, short heading)
    {
        lock (_lock)
        {
            var before = ToCell(npc.X, npc.Y);
            var after = ToCell(x, y);
            if (before != after)
            {
                var cells = _zones[npc.Space];
                var oldCell = cells[before];
                oldCell.Remove(npc);
                if (oldCell.Count == 0)
                    cells.Remove(before);
                GetCell(cells, after).Add(npc);
            }

            npc.SetPosition(x, y, z, heading);
        }
    }

    public IReadOnlyList<SpawnedNpc> QueryNearby(WorldSpace space, float x, float y, float radius, int maxCount)
    {
        lock (_lock)
        {
            var cells = GetZone(space);
            int cellRadius = (int)MathF.Ceiling(radius / CellSize);
            var (cellX, cellY) = ToCell(x, y);
            float rangeSq = radius * radius;
            var nearby = new List<(SpawnedNpc Npc, float Distance)>();
            for (int dx = -cellRadius; dx <= cellRadius; dx++)
            {
                for (int dy = -cellRadius; dy <= cellRadius; dy++)
                {
                    if (!cells.TryGetValue((cellX + dx, cellY + dy), out var bucket))
                        continue;
                    foreach (var npc in bucket)
                    {
                        float dX = npc.X - x;
                        float dY = npc.Y - y;
                        float distance = dX * dX + dY * dY;
                        if (npc.Alive && distance <= rangeSq)
                            nearby.Add((npc, distance));
                    }
                }
            }

            return nearby.OrderBy(item => item.Distance).ThenBy(item => item.Npc.GameId)
                .Take(maxCount).Select(item => item.Npc).ToArray();
        }
    }

    private Dictionary<(int X, int Y), HashSet<SpawnedNpc>> GetZone(WorldSpace space)
    {
        if (_zones.TryGetValue(space, out var cells))
            return cells;

        cells = new Dictionary<(int, int), HashSet<SpawnedNpc>>();
        var zoneSpawns = catalog.GetZoneSpawns(space.ZoneId).Distinct().ToArray();
        var presentTemplates = new HashSet<(int Hz, int Tid)>();
        foreach (var spawn in zoneSpawns)
        {
            if (space.IsPrivate && catalog.IsEncounterTemplate(space.ZoneId, new(spawn.HuntingZoneId, spawn.TemplateId)))
                continue;
            if (catalog.TryGetNpc(spawn.HuntingZoneId, spawn.TemplateId, out var template) && template is { ShapeId: > 0 })
            {
                AddNpc(cells, space, template, spawn.X, spawn.Y, spawn.Z, 0);
                presentTemplates.Add((spawn.HuntingZoneId, spawn.TemplateId));
            }
        }

        // Deterministically scatter ambient critter mobs from DataCenter NpcData around existing zone anchors,
        // matching PeaceState roaming territories (non-aggressive, clustered herd + scattered burrowers).
        if (zoneSpawns.Length >= 4)
        {
            foreach (var hzGroup in zoneSpawns.GroupBy(s => s.HuntingZoneId))
            {
                var critters = catalog.GetAmbientCritterTemplates(hzGroup.Key)
                    .Where(t => !presentTemplates.Contains((t.HuntingZoneId, t.TemplateId)))
                    .ToArray();
                if (critters.Length == 0)
                    continue;

                var anchors = hzGroup.ToArray();
                int count = Math.Clamp(anchors.Length / 2, 8, 28);
                for (int i = 0; i < count; i++)
                {
                    var critter = critters[i % critters.Length];
                    var anchor = anchors[(i * 5) % anchors.Length];
                    uint hash = (uint)(space.ZoneId * 73856093 ^ critter.HuntingZoneId * 19349663 ^ critter.TemplateId * 83492791 ^ (i + 1) * 2654435761u);
                    float angle = (hash % 360u) * (MathF.PI / 180f);
                    float dist = 160f + ((hash >> 9) % 260u);
                    float cx = anchor.X + MathF.Cos(angle) * dist;
                    float cy = anchor.Y + MathF.Sin(angle) * dist;
                    short heading = (short)((hash >> 17) & 0xFFFF);
                    AddNpc(cells, space, critter, cx, cy, anchor.Z, heading, isAmbientCritter: true);
                }
            }
        }

        _zones.Add(space, cells);
        return cells;
    }

    private SpawnedNpc AddNpc(Dictionary<(int, int), HashSet<SpawnedNpc>> cells, WorldSpace space, NpcTemplateInfo template,
        float x, float y, float z, short heading, bool isAmbientCritter = false)
    {
        var npc = new SpawnedNpc(++_nextGameId, space, template, x, y, z, heading, isAmbientCritter)
        {
            Behavior = rules.FindNpc(template.HuntingZoneId, template.TemplateId)?.Behavior
        };
        GetCell(cells, ToCell(x, y)).Add(npc);
        _byGameId.Add(npc.GameId, npc);
        return npc;
    }

    private static HashSet<SpawnedNpc> GetCell(Dictionary<(int, int), HashSet<SpawnedNpc>> cells, (int, int) cell)
    {
        if (!cells.TryGetValue(cell, out var bucket))
            cells.Add(cell, bucket = []);
        return bucket;
    }
}
