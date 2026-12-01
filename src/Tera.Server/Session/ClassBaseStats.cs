// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Server;

/// <summary>
/// Per-class base stat profiles for all 13 TERA classes (0=Warrior .. 12=Valkyrie).
/// </summary>
public readonly record struct ClassBaseStats(
    long BaseHp,
    long HpPerLevel,
    int BaseMp,
    int MpPerLevel,
    int Power,
    int Endurance,
    int ImpactFactor,
    int BalanceFactor,
    float CritRate,
    float CritResist,
    short AttackSpeed,
    short RunSpeed)
{
    public static readonly ClassBaseStats Default = new(4500, 500, 1900, 100, 50, 50, 50, 50, 50f, 50f, 100, 150);

    public static ClassBaseStats ForClass(int characterClass) => characterClass switch
    {
        0 => new(5100, 560, 1900, 100, 58, 56, 56, 58, 56f, 52f, 112, 155), // Warrior
        1 => new(5600, 620, 1900, 100, 52, 66, 60, 66, 46f, 58f, 100, 150), // Lancer
        2 => new(4900, 540, 1900, 100, 62, 52, 58, 54, 58f, 50f, 106, 155), // Slayer
        3 => new(5300, 590, 1900, 100, 66, 58, 66, 62, 54f, 54f, 96, 148),  // Berserker
        4 => new(4500, 500, 1900, 100, 64, 46, 48, 46, 54f, 48f, 104, 150), // Sorcerer
        5 => new(4700, 510, 1900, 100, 60, 48, 52, 48, 60f, 50f, 108, 155), // Archer
        6 => new(4600, 490, 2200, 120, 48, 50, 44, 48, 44f, 54f, 102, 150), // Priest
        7 => new(4600, 490, 2200, 120, 50, 48, 46, 46, 48f, 52f, 104, 152), // Mystic (Elementalist)
        8 => new(4850, 530, 1900, 100, 62, 50, 54, 52, 58f, 50f, 110, 155), // Reaper (Soulless)
        9 => new(4950, 540, 1900, 100, 62, 54, 56, 54, 56f, 52f, 104, 150), // Gunner (Engineer)
        10 => new(5500, 610, 1900, 100, 60, 64, 62, 64, 52f, 56f, 106, 152), // Brawler (Fighter)
        11 => new(4650, 505, 1950, 100, 62, 46, 50, 48, 62f, 50f, 114, 158), // Ninja (Assassin)
        12 => new(5000, 550, 1900, 100, 64, 54, 58, 56, 58f, 52f, 110, 155), // Valkyrie (Glaiver)
        _ => Default
    };

    public long MaxHpAt(int level) => BaseHp + Math.Max(1, level) * HpPerLevel;
    public int MaxMpAt(int level) => BaseMp + Math.Max(1, level) * MpPerLevel;
}
