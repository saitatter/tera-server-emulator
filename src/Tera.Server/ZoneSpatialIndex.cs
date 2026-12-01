// SPDX-License-Identifier: AGPL-3.0-only

using Tera.DataCenter;

namespace Tera.Server;

internal sealed class ZoneSpatialIndex(GameDataCatalog catalog)
{
    private const float CellSize = 2000f;
    private readonly object _lock = new();
    private readonly Dictionary<int, Dictionary<(int X, int Y), HashSet<SpawnedNpc>>> _zones = new();
    private readonly Dictionary<ulong, SpawnedNpc> _byGameId = new();
    private ulong _nextGameId = 0x0000A000_00000001UL;

    private static (int X, int Y) ToCell(float x, float y) =>
        ((int)MathF.Floor(x / CellSize), (int)MathF.Floor(y / CellSize));

    public SpawnedNpc? FindNpc(ulong gameId)
    {
        lock (_lock)
            return _byGameId.GetValueOrDefault(gameId);
    }

    public SpawnedNpc AddNpc(int zoneId, NpcTemplateInfo template, float x, float y, float z, short heading)
    {
        lock (_lock)
        {
            var cells = GetZone(zoneId);
            return AddNpc(cells, zoneId, template, x, y, z, heading);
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
                var cells = _zones[npc.ZoneId];
                var oldCell = cells[before];
                oldCell.Remove(npc);
                if (oldCell.Count == 0)
                    cells.Remove(before);
                GetCell(cells, after).Add(npc);
            }

            npc.SetPosition(x, y, z, heading);
        }
    }

    public IReadOnlyList<SpawnedNpc> QueryNearby(int zoneId, float x, float y, float radius, int maxCount)
    {
        lock (_lock)
        {
            var cells = GetZone(zoneId);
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

    private Dictionary<(int X, int Y), HashSet<SpawnedNpc>> GetZone(int zoneId)
    {
        if (_zones.TryGetValue(zoneId, out var cells))
            return cells;

        cells = new Dictionary<(int, int), HashSet<SpawnedNpc>>();
        var zoneSpawns = catalog.GetZoneSpawns(zoneId).Distinct().ToArray();
        var presentTemplates = new HashSet<(int Hz, int Tid)>();
        foreach (var spawn in zoneSpawns)
        {
            if (catalog.TryGetNpc(spawn.HuntingZoneId, spawn.TemplateId, out var template) && template is { ShapeId: > 0 })
            {
                AddNpc(cells, zoneId, template, spawn.X, spawn.Y, spawn.Z, 0);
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
                    uint hash = (uint)(zoneId * 73856093 ^ critter.HuntingZoneId * 19349663 ^ critter.TemplateId * 83492791 ^ (i + 1) * 2654435761u);
                    float angle = (hash % 360u) * (MathF.PI / 180f);
                    float dist = 160f + ((hash >> 9) % 260u);
                    float cx = anchor.X + MathF.Cos(angle) * dist;
                    float cy = anchor.Y + MathF.Sin(angle) * dist;
                    short heading = (short)((hash >> 17) & 0xFFFF);
                    AddNpc(cells, zoneId, critter, cx, cy, anchor.Z, heading, isAmbientCritter: true);
                }
            }
        }

        _zones.Add(zoneId, cells);
        return cells;
    }

    private SpawnedNpc AddNpc(Dictionary<(int, int), HashSet<SpawnedNpc>> cells, int zoneId, NpcTemplateInfo template,
        float x, float y, float z, short heading, bool isAmbientCritter = false)
    {
        var npc = new SpawnedNpc(++_nextGameId, zoneId, template, x, y, z, heading, isAmbientCritter);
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
