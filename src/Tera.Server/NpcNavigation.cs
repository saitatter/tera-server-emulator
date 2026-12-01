// SPDX-License-Identifier: AGPL-3.0-only

using System.Numerics;

namespace Tera.Server;

internal sealed class NpcNavigation(IEnumerable<NavigationBlocker> blockers)
{
    private const float Clearance = 24f;
    private readonly ILookup<int, NavigationBlocker> _zones = blockers
        .Where(b => b.MinX < b.MaxX && b.MinY < b.MaxY).ToLookup(b => b.ZoneId);

    public bool CanTravelDirectly(int zone, Vector2 start, Vector2 destination) =>
        !_zones[zone].Any(blocker => Intersects(blocker, start, destination));

    public Vector2? NextWaypoint(int zone, Vector2 start, Vector2 destination)
    {
        var obstacles = _zones[zone];
        if (!obstacles.Any(b => Intersects(b, start, destination)))
            return destination;

        var points = new List<Vector2> { start, destination };
        foreach (var b in obstacles)
        {
            AddCorner(new(b.MinX - Clearance, b.MinY - Clearance));
            AddCorner(new(b.MinX - Clearance, b.MaxY + Clearance));
            AddCorner(new(b.MaxX + Clearance, b.MinY - Clearance));
            AddCorner(new(b.MaxX + Clearance, b.MaxY + Clearance));
        }

        var visited = new bool[points.Count];
        var costs = new float[points.Count];
        Array.Fill(costs, float.PositiveInfinity);
        costs[0] = 0f;
        var firstStep = new int[points.Count];
        for (int i = 0; i < points.Count; i++)
        {
            int current = -1;
            for (int candidate = 0; candidate < points.Count; candidate++)
            {
                if (!visited[candidate] && float.IsFinite(costs[candidate]) && (current < 0 || costs[candidate] < costs[current]))
                    current = candidate;
            }
            if (current < 0)
                return null;
            if (current == 1)
                return points[firstStep[current]];
            visited[current] = true;
            for (int next = 1; next < points.Count; next++)
            {
                if (visited[next])
                    continue;
                float cost = costs[current] + Vector2.Distance(points[current], points[next]);
                if (cost >= costs[next] || obstacles.Any(b => Intersects(b, points[current], points[next])))
                    continue;
                costs[next] = cost;
                firstStep[next] = current == 0 ? next : firstStep[current];
            }
        }
        return null;

        void AddCorner(Vector2 corner)
        {
            if (Vector2.DistanceSquared(start, corner) > 0.01f)
                points.Add(corner);
        }
    }

    private static bool Intersects(NavigationBlocker blocker, Vector2 start, Vector2 end)
    {
        float entry = 0f, exit = 1f;
        return Clip(start.X, end.X - start.X, blocker.MinX, blocker.MaxX, ref entry, ref exit)
            && Clip(start.Y, end.Y - start.Y, blocker.MinY, blocker.MaxY, ref entry, ref exit);

        static bool Clip(float origin, float delta, float min, float max, ref float entry, ref float exit)
        {
            if (delta == 0f)
                return origin >= min && origin <= max;
            float a = (min - origin) / delta, b = (max - origin) / delta;
            entry = Math.Max(entry, Math.Min(a, b));
            exit = Math.Min(exit, Math.Max(a, b));
            return entry <= exit;
        }
    }
}
