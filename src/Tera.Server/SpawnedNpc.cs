// SPDX-License-Identifier: AGPL-3.0-only

using Tera.DataCenter;

namespace Tera.Server;

/// <summary>
/// Live runtime instance of a spawned NPC or monster in a world zone.
/// Tracks current HP, alive state, aggro target, and respawn coordinates.
/// </summary>
public sealed class SpawnedNpc
{
    private readonly object _lock = new();

    public ulong GameId { get; }
    public int ZoneId { get; }
    public NpcTemplateInfo Template { get; }
    public float SpawnX { get; }
    public float SpawnY { get; }
    public float SpawnZ { get; }
    public short SpawnHeading { get; }

    public float X { get; private set; }
    public float Y { get; private set; }
    public float Z { get; private set; }
    public short Heading { get; private set; }

    public long MaxHp { get; }
    public long CurrentHp { get; private set; }
    public bool Alive { get; private set; } = true;
    public ulong AggroTargetGameId { get; private set; }
    public long LastRetaliationMs { get; private set; }
    internal long RespawnAtMs { get; set; }
    internal long NextRoamCheckMs { get; set; }
    internal float RoamDestX { get; set; }
    internal float RoamDestY { get; set; }
    internal bool IsRoaming { get; set; }

    public bool IsHostile => !Template.IsVillager;
    public bool IsAmbientCritter { get; }
    public bool IsBoss => MaxHp >= 50_000;

    public SpawnedNpc(
        ulong gameId,
        int zoneId,
        NpcTemplateInfo template,
        float x,
        float y,
        float z,
        short heading,
        bool isAmbientCritter = false)
    {
        GameId = gameId;
        ZoneId = zoneId;
        Template = template;
        IsAmbientCritter = isAmbientCritter;
        SpawnX = X = RoamDestX = x;
        SpawnY = Y = RoamDestY = y;
        SpawnZ = Z = z;
        SpawnHeading = Heading = heading;
        MaxHp = Math.Max(100, template.MaxHp);
        CurrentHp = MaxHp;
    }

    public (long NewHp, bool Killed, bool WasAlive) ApplyDamage(long damage, ulong attackerGameId)
    {
        lock (_lock)
        {
            if (!Alive)
                return (0, false, false);

            AggroTargetGameId = attackerGameId;
            CurrentHp = Math.Max(0, CurrentHp - Math.Max(1, damage));
            bool killed = CurrentHp == 0;
            if (killed)
            {
                Alive = false;
                AggroTargetGameId = 0;
            }
            return (CurrentHp, killed, true);
        }
    }

    public bool TryConsumeRetaliationCooldown(long nowMs, ulong target, long cooldownMs = 2000)
    {
        lock (_lock)
        {
            if (!Alive || AggroTargetGameId != target || nowMs - LastRetaliationMs < cooldownMs)
                return false;
            LastRetaliationMs = nowMs;
            return true;
        }
    }

    internal void SetPosition(float x, float y, float z, short heading) => (X, Y, Z, Heading) = (x, y, z, heading);

    internal void ClearAggro()
    {
        lock (_lock)
            AggroTargetGameId = 0;
    }

    public void Restore()
    {
        lock (_lock)
        {
            CurrentHp = MaxHp;
            Alive = true;
            AggroTargetGameId = 0;
            LastRetaliationMs = 0;
        }
    }

    public short ComputeHpLevel()
    {
        if (MaxHp <= 0 || CurrentHp <= 0)
            return 0;
        double ratio = (double)CurrentHp / MaxHp;
        return (short)Math.Clamp((int)Math.Ceiling(ratio * 5.0), 1, 5);
    }

    public float DistanceSqTo(float x, float y, float z)
    {
        float dx = X - x;
        float dy = Y - y;
        float dz = Z - z;
        return dx * dx + dy * dy + dz * dz;
    }
}
