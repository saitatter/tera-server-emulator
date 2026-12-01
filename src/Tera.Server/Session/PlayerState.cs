// SPDX-License-Identifier: AGPL-3.0-only

using System.Numerics;
using Tera.Database;
using Tera.Protocol.Generated;
using Tera.Protocol.Packets;

namespace Tera.Server;

internal readonly record struct PlayerAction(uint ActionId, ulong SkillId, Vector3 Origin, uint Stage = 0);
internal sealed record ActiveAbnormality(
    uint Id,
    ulong Source,
    long ExpiresAtMs,
    int Stacks,
    short SpeedBonus = 0,
    int PowerBonus = 0,
    int EnduranceBonus = 0,
    int PeriodicHpDelta = 0,
    int TickIntervalMs = 0,
    long NextTickAtMs = 0)
{
    public bool HasStatModifier => SpeedBonus != 0 || PowerBonus != 0 || EnduranceBonus != 0;
}

/// <summary>
/// Holds the in-world gameplay state for an active character (vitals, progression,
/// combat status, skill cooldowns, coordinates, and AOI visibility), decoupled from TCP transport.
/// </summary>
public sealed class PlayerState(IReadOnlyDictionary<int, long>? experienceThresholds = null)
{
    public CharacterRecord? ActiveCharacter { get; private set; }
    public ulong GameId { get; private set; }
    public uint TemplateId { get; private set; }
    public int ZoneVisit { get; private set; }
    public int CurrentZoneId { get; private set; }
    public float X { get; private set; }
    public float Y { get; private set; }
    public float Z { get; private set; }
    public short Heading { get; private set; }

    public int Level { get; private set; } = 1;
    public long Exp { get; private set; }
    public ClassBaseStats ClassStats => ActiveCharacter is { } ch ? ClassBaseStats.ForClass(ch.Class) : ClassBaseStats.Default;
    public long MaxHp => ClassStats.MaxHpAt(Level);
    public long CurrentHp { get; private set; } = 5000;
    public int MaxMp => ClassStats.MaxMpAt(Level);
    public int CurrentMp { get; private set; } = 2000;
    public const int MaxStamina = 1000;
    public int CurrentStamina { get; set; }
    public long Money { get; private set; } = 100000;
    public bool Alive { get; private set; } = true;
    public uint MountId { get; set; }
    public int BonusAttack { get; set; }
    public int BonusAttackMin { get; set; }
    public int BonusDefense { get; set; }
    public int BonusImpact { get; set; }
    public int BonusBalance { get; set; }
    public float EquipmentItemLevel { get; set; }

    internal PlayerAction? ActiveSkill { get; set; }
    internal uint? PressedSkillActionId { get; set; }
    internal (int QuestId, int Step, uint MovieId)? QuestMovie { get; set; }
    internal long CollectionRefreshAt { get; set; }
    internal Dictionary<uint, Queue<long>> SkillCooldowns { get; } = [];
    internal Dictionary<int, long> SharedCooldowns { get; } = [];
    internal Dictionary<uint, ActiveAbnormality> ActiveAbnormalities { get; } = [];
    internal long SkillInvincibleUntil { get; set; }
    internal (int Type, int Id)? ShopContract { get; set; }
    internal long LastCombatTimeMs { get; private set; }
    internal bool InCombatStance { get; set; }
    internal float LastSavedX { get; set; } = float.NaN;
    internal float LastSavedY { get; set; } = float.NaN;
    internal float LastSavedZ { get; set; } = float.NaN;
    internal int LastSavedZoneId { get; set; }
    internal long LastLocationSaveMs { get; set; }
    internal HashSet<ulong> VisibleNpcIds { get; } = [];
    internal HashSet<ulong> VisiblePeerIds { get; } = [];
    internal bool HasWorldMovement { get; set; }
    internal Dictionary<ulong, short> VisibleQuestMarkers { get; } = [];
    internal HashSet<int> HiddenTrackedQuests { get; } = [];
    internal float LastAoiX { get; set; } = float.NaN;
    internal float LastAoiY { get; set; } = float.NaN;

    public static long ExpRequiredForLevel(int level) =>
        level <= 1 ? 500L : (long)Math.Round(500.0 * Math.Pow(level, 2.2));

    internal long ExperienceThreshold(int level) =>
        experienceThresholds?.GetValueOrDefault(level) is > 0 and var threshold ? threshold : ExpRequiredForLevel(level);

    public static long MaxHpAt(int level) => 4500L + level * 500L;
    public static int MaxMpAt(int level) => 1900 + level * 100;

    public static bool IsWorldPosition(float x, float y, float z) =>
        MathF.Abs(x) <= 1_000_000f && MathF.Abs(y) <= 1_000_000f && MathF.Abs(z) <= 1_000_000f;

    public void AttachCharacter(CharacterRecord character, ulong gameId)
    {
        ActiveCharacter = character;
        GameId = gameId;
        TemplateId = TeraTemplateId.Compute(character.Race, character.Gender, character.Class);
        Heading = character.Heading;
        Level = Math.Clamp(character.Level, 1, 70);
        Exp = Math.Max(0, character.Exp);
        CurrentHp = character.Hp > 0 ? Math.Min(character.Hp, MaxHp) : MaxHp;
        CurrentMp = Math.Clamp(character.Mp, 0, MaxMp);
        Money = Math.Max(0, character.Money);
        Alive = CurrentHp > 0;
        BeginWorldLoad(character.ZoneId, character.X, character.Y, character.Z);
    }

    public void BeginWorldLoad(int zoneId, float x, float y, float z, short? heading = null)
    {
        ZoneVisit++;
        HasWorldMovement = false;
        ActiveSkill = null;
        PressedSkillActionId = null;
        QuestMovie = null;
        CollectionRefreshAt = 0;
        SkillInvincibleUntil = 0;
        ShopContract = null;
        ActiveAbnormalities.Clear();
        CurrentZoneId = zoneId;
        X = x;
        Y = y;
        Z = z;
        Heading = heading ?? Heading;
    }

    public void Reset()
    {
        ActiveCharacter = null;
        GameId = 0;
        TemplateId = 0;
        MountId = 0;
        BonusAttack = 0;
        BonusAttackMin = 0;
        BonusDefense = 0;
        BonusImpact = 0;
        BonusBalance = 0;
        EquipmentItemLevel = 0;
        ActiveSkill = null;
        PressedSkillActionId = null;
        QuestMovie = null;
        SkillCooldowns.Clear();
        SharedCooldowns.Clear();
        ActiveAbnormalities.Clear();
        SkillInvincibleUntil = 0;
        ShopContract = null;
        InCombatStance = false;
        VisibleNpcIds.Clear();
        VisibleQuestMarkers.Clear();
        HiddenTrackedQuests.Clear();
    }

    public (long NewHp, bool Died) ApplyDamage(long amount)
    {
        if (!Alive || amount <= 0 || Environment.TickCount64 < SkillInvincibleUntil)
            return (CurrentHp, false);

        CurrentHp = Math.Max(0, CurrentHp - amount);
        bool died = CurrentHp == 0;
        if (died)
            Alive = false;
        return (CurrentHp, died);
    }

    public void Heal(long hpAmount, int mpAmount)
    {
        if (!Alive)
            return;
        CurrentHp = Math.Min(MaxHp, CurrentHp + Math.Max(0, hpAmount));
        CurrentMp = Math.Min(MaxMp, CurrentMp + Math.Max(0, mpAmount));
    }

    public void RestoreFullVitals()
    {
        Alive = true;
        CurrentHp = MaxHp;
        CurrentMp = MaxMp;
    }

    public void MarkCombatActivity() => LastCombatTimeMs = Environment.TickCount64;

    public bool RegenerateVitals(long nowMs, out long hpDiff, out int mpDiff)
    {
        hpDiff = 0;
        mpDiff = 0;
        if (!Alive || ActiveCharacter is null)
            return false;

        bool inCombat = nowMs - LastCombatTimeMs < 5_000;
        if (!inCombat && CurrentHp < MaxHp)
        {
            long rate = Math.Max(50L, MaxHp / 20);
            long nextHp = Math.Min(MaxHp, CurrentHp + rate);
            hpDiff = nextHp - CurrentHp;
            CurrentHp = nextHp;
        }

        if (CurrentMp < MaxMp)
        {
            int rate = inCombat ? Math.Max(15, MaxMp / 50) : Math.Max(40, MaxMp / 16);
            int nextMp = Math.Min(MaxMp, CurrentMp + rate);
            mpDiff = nextMp - CurrentMp;
            CurrentMp = nextMp;
        }

        return hpDiff > 0 || mpDiff > 0;
    }

    public void ConsumeMp(int amount) =>
        CurrentMp = Math.Max(0, CurrentMp - Math.Max(0, amount));

    public CharacterProgression CalculateReward(long gainedExp, long moneyDelta, out int levelsGained)
    {
        int level = Level;
        long exp = Exp;
        levelsGained = 0;
        if (gainedExp > 0 && level < 70)
        {
            exp = gainedExp > long.MaxValue - exp ? long.MaxValue : exp + gainedExp;
            while (level < 70 && exp >= ExperienceThreshold(level))
            {
                exp -= ExperienceThreshold(level);
                level++;
            }

            if (level == 70)
                exp = 0;
            levelsGained = level - Level;
        }
        long money = moneyDelta > long.MaxValue - Money ? long.MaxValue : Math.Max(0, Money + moneyDelta);
        return new CharacterProgression(level, exp, levelsGained > 0 ? ClassStats.MaxHpAt(level) : CurrentHp,
            levelsGained > 0 ? ClassStats.MaxMpAt(level) : CurrentMp, money);
    }

    public void ApplyProgression(CharacterProgression state)
    {
        (Level, Exp, CurrentHp, CurrentMp, Money) = state;
        Alive = CurrentHp > 0;
        if (ActiveCharacter is { } character)
            ActiveCharacter = character with { Level = Level, Exp = Exp, Hp = CurrentHp, Mp = CurrentMp, Money = Money };
    }

    public bool UpdatePosition(float x, float y, float z, short heading)
    {
        if (!IsWorldPosition(x, y, z))
            return false;

        // Ignore subnormal/origin corruption (e.g. from malformed packet decode)
        if (MathF.Abs(x) < 1e-3f && MathF.Abs(y) < 1e-3f && MathF.Abs(z) < 1e-3f)
            return false;

        X = x;
        Y = y;
        Z = z;
        Heading = heading;
        return true;
    }

    public SPlayerStatUpdatePacket BuildStatUpdatePacket()
    {
        var cls = ClassStats;
        int power = cls.Power + Level * 2;
        int endurance = cls.Endurance + Level * 2;
        int atkMin = 80 + Level * 25 + (BonusAttackMin > 0 ? BonusAttackMin : BonusAttack);
        int atkMax = 120 + Level * 35 + BonusAttack;
        int def = 80 + Level * 15 + BonusDefense;
        int abnPower = 0;
        int abnEndurance = 0;
        short abnSpeed = 0;
        foreach (var abn in ActiveAbnormalities.Values)
        {
            abnPower += abn.PowerBonus;
            abnEndurance += abn.EnduranceBonus;
            abnSpeed += abn.SpeedBonus;
        }
        return new()
        {
            Hp = CurrentHp,
            Mp = CurrentMp,
            Drain = 0,
            MaxHp = MaxHp,
            MaxMp = MaxMp,
            Power = power,
            Endurance = endurance,
            PowerBonus = abnPower,
            EnduranceBonus = abnEndurance,
            CritRate = cls.CritRate,
            CritResist = cls.CritResist,
            AttackSpeed = cls.AttackSpeed,
            RunSpeed = cls.RunSpeed,
            ImpactFactor = cls.ImpactFactor + BonusImpact,
            BalanceFactor = cls.BalanceFactor + BonusBalance,
            AttackMin = atkMin,
            AttackMax = atkMax,
            AttackPhysicalMin = atkMin,
            AttackPhysicalMax = atkMax,
            AttackMagicalMin = atkMin,
            AttackMagicalMax = atkMax,
            TotalAttack = atkMax,
            Defense = def,
            DefensePhysical = def,
            DefenseMagical = def,
            TotalDefense = def,
            RunSpeedBonus = (short)((MountId != 0 ? 130 : 0) + abnSpeed),
            Level = (ushort)Level,
            TrueLevel = Level,
            Alive = Alive,
            Condition = 120,
            ConditionMax = 120,
            Stamina = 1000,
            StaminaMax = 1000,
            ItemLevel = EquipmentItemLevel,
            ItemLevelInventory = EquipmentItemLevel
        };
    }
}
