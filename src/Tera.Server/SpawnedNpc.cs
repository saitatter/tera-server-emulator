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
    public int ZoneId => Space.ZoneId;
    internal WorldSpace Space { get; }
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
    internal ulong AlertTargetGameId { get; set; }
    internal ulong ObservedTargetGameId => AggroTargetGameId != 0 ? AggroTargetGameId : AlertTargetGameId;
    internal short Status => !Alive ? (short)4 : AggroTargetGameId != 0 ? (short)2 : AlertTargetGameId != 0 ? (short)1 : (short)0;
    private long _nextAttackAt;
    private readonly Dictionary<int, long> _attackCooldowns = [];
    internal long RespawnAtMs { get; set; }
    internal long NextRoamCheckMs { get; set; }
    internal QuestPosition[] PatrolPoints { get; init; } = [];
    internal QuestPosition? RoamTarget { get; set; }

    public bool IsHostile => !IsAmbientCritter && !Template.IsVillager;
    internal bool CanBeAttacked => !IsCompanion && !Template.IsVillager;
    public bool IsAmbientCritter { get; }
    internal bool IsEncounterNpc { get; set; }
    internal (int TemplateId, QuestPosition Position)? WorkOrigin { get; set; }
    internal bool IsEncounterBoss { get; set; }
    internal bool IsCompanion { get; set; }
    internal NpcBehavior? Behavior { get; init; }
    internal float AggroRadius => Behavior?.AggroRange ?? (Template.Perception is { Aggressive: true } profile ? profile.ViewRadius : 0f);
    internal float AttackRange => Math.Clamp(Behavior?.AttackRange ?? 180f, 20f, 10_000f);
    public bool IsBoss => IsEncounterBoss || MaxHp >= 50_000;

    internal void Retire()
    {
        lock (_lock)
        {
            Alive = false;
            CurrentHp = 0;
            AggroTargetGameId = 0;
            AlertTargetGameId = 0;
        }
    }

    internal bool TryAggro(ulong target)
    {
        lock (_lock)
        {
            if (!Alive || AggroTargetGameId != 0)
                return false;
            AggroTargetGameId = target;
            AlertTargetGameId = 0;
            return true;
        }
    }

    internal SpawnedNpc(
        ulong gameId,
        WorldSpace space,
        NpcTemplateInfo template,
        float x,
        float y,
        float z,
        short heading,
        bool isAmbientCritter = false)
    {
        GameId = gameId;
        Space = space;
        Template = template;
        IsAmbientCritter = isAmbientCritter;
        SpawnX = X = x;
        SpawnY = Y = y;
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

            if (IsHostile)
            {
                AggroTargetGameId = attackerGameId;
                AlertTargetGameId = 0;
            }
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

    internal bool TryBeginAttack(long nowMs, ulong target, int skill, int durationMs, int cooldownMs)
    {
        lock (_lock)
        {
            if (!Alive || AggroTargetGameId != target || nowMs < _nextAttackAt
                || nowMs < _attackCooldowns.GetValueOrDefault(skill))
                return false;
            _nextAttackAt = nowMs + durationMs;
            _attackCooldowns[skill] = nowMs + cooldownMs;
            return true;
        }
    }

    internal bool IsAttacking(long nowMs) => nowMs < Interlocked.Read(ref _nextAttackAt);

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
            _nextAttackAt = 0;
            AlertTargetGameId = 0;
            _attackCooldowns.Clear();
            RoamTarget = null;
            NextRoamCheckMs = 0;
        }
    }

    public short ComputeHpLevel()
    {
        if (MaxHp <= 0 || CurrentHp <= 0)
            return 0;
        return (short)(CurrentHp * 5.0 / MaxHp);
    }

    public float DistanceSqTo(float x, float y, float z)
    {
        float dx = X - x;
        float dy = Y - y;
        float dz = Z - z;
        return dx * dx + dy * dy + dz * dz;
    }
}
