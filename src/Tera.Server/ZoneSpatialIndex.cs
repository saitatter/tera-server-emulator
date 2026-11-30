// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Tera.DataCenter;

namespace Tera.Server;

/// <summary>
/// Cell-based spatial index (inspired by MapSpatialIndex) that manages shared per-zone NPC/monster
/// instances and supports fast Area-of-Interest (AOI) streaming as players walk across a continent.
/// </summary>
public sealed class ZoneSpatialIndex
{
    public const float CellSize = 2000f;

    private readonly GameDataCatalog _catalog;
    private readonly ConcurrentDictionary<int, ConcurrentDictionary<(int Cx, int Cy), List<SpawnedNpc>>> _zones = new();
    private readonly ConcurrentDictionary<ulong, SpawnedNpc> _byGameId = new();
    private readonly ConcurrentDictionary<string, byte> _materializedSpawns = new();
    private long _nextNpcGameId = 0x0000A000_00000001L;

    public ZoneSpatialIndex(GameDataCatalog catalog)
    {
        _catalog = catalog;
    }

    public static (int Cx, int Cy) ToCell(float x, float y) =>
        ((int)MathF.Floor(x / CellSize), (int)MathF.Floor(y / CellSize));

    public bool TryGetNpc(ulong gameId, out SpawnedNpc? npc) =>
        _byGameId.TryGetValue(gameId, out npc);

    public SpawnedNpc AddDynamicNpc(int zoneId, NpcTemplateInfo template, float x, float y, float z, short heading)
    {
        ulong gameId = (ulong)Interlocked.Increment(ref _nextNpcGameId);
        var instance = new SpawnedNpc(gameId, zoneId, template, x, y, z, heading);
        InsertInstance(instance);
        return instance;
    }

    /// <summary>
    /// Ensures official DataCenter spawns near (x, y) in <paramref name="zoneId"/> are materialized
    /// into shared runtime <see cref="SpawnedNpc"/> instances and returns all living NPCs within radius.
    /// </summary>
    public IReadOnlyList<SpawnedNpc> QueryNearby(int zoneId, float x, float y, float radius = 5500f, int maxCount = 65)
    {
        // Materialize official spawns around the player once per unique spawn point
        var catalogSpawns = _catalog.GetNearbySpawns(zoneId, x, y, radius, maxCount);
        foreach (var (sp, tmpl) in catalogSpawns)
        {
            string spawnKey = $"{zoneId}:{sp.HuntingZoneId}:{sp.TemplateId}:{(int)sp.X}:{(int)sp.Y}";
            if (_materializedSpawns.TryAdd(spawnKey, 0))
            {
                ulong gameId = (ulong)Interlocked.Increment(ref _nextNpcGameId);
                var instance = new SpawnedNpc(gameId, zoneId, tmpl, sp.X, sp.Y, sp.Z, heading: 0);
                InsertInstance(instance);
            }
        }

        if (!_zones.TryGetValue(zoneId, out var grid))
            return [];

        int cellRadius = (int)MathF.Ceiling(radius / CellSize);
        var (cx, cy) = ToCell(x, y);
        float rSq = radius * radius;
        var results = new List<(SpawnedNpc Npc, float DistSq)>();

        for (int dx = -cellRadius; dx <= cellRadius; dx++)
        {
            for (int dy = -cellRadius; dy <= cellRadius; dy++)
            {
                if (!grid.TryGetValue((cx + dx, cy + dy), out var bucket))
                    continue;

                lock (bucket)
                {
                    foreach (var npc in bucket)
                    {
                        if (!npc.Alive) continue;
                        float ddx = npc.X - x;
                        float ddy = npc.Y - y;
                        float distSq = ddx * ddx + ddy * ddy;
                        if (distSq <= rSq)
                            results.Add((npc, distSq));
                    }
                }
            }
        }

        results.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));
        if (results.Count > maxCount)
            results.RemoveRange(maxCount, results.Count - maxCount);

        return results.Select(r => r.Npc).ToList();
    }

    public IReadOnlyList<SpawnedNpc> FindCombatTargets(
        int zoneId,
        float x,
        float y,
        float z,
        ulong explicitTarget,
        float maxRange = 380f,
        int maxTargets = 4)
    {
        if (explicitTarget != 0 && _byGameId.TryGetValue(explicitTarget, out var direct)
            && direct.Alive && direct.IsHostile && direct.ZoneId == zoneId
            && direct.DistanceSqTo(x, y, z) <= 850f * 850f)
        {
            return [direct];
        }

        var nearby = QueryNearby(zoneId, x, y, radius: maxRange, maxCount: 32);
        float maxRangeSq = maxRange * maxRange;
        return nearby
            .Where(n => n.Alive && n.IsHostile)
            .Select(n => (Npc: n, DistSq: n.DistanceSqTo(x, y, z)))
            .Where(t => t.DistSq <= maxRangeSq)
            .OrderBy(t => t.DistSq)
            .Take(maxTargets)
            .Select(t => t.Npc)
            .ToList();
    }

    private void InsertInstance(SpawnedNpc instance)
    {
        _byGameId[instance.GameId] = instance;
        var grid = _zones.GetOrAdd(instance.ZoneId, _ => new ConcurrentDictionary<(int, int), List<SpawnedNpc>>());
        var bucket = grid.GetOrAdd(ToCell(instance.X, instance.Y), _ => []);
        lock (bucket)
        {
            bucket.Add(instance);
        }
    }
}
