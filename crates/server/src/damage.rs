// SPDX-License-Identifier: AGPL-3.0-only

//! Skill damage as the reference server computes it.
//!
//! The order of operations and the balance constants come from the TW `100.02` server
//! datasheets (`WorldData`, `UserData`, `NpcData`). GF `115.02` ships skill coefficients and
//! NPC attack and defence but strips these tables, so they are reproduced here as the
//! reference baseline. The engine has no packet or world access; callers supply the stats
//! and a random source.
//!
//! One hit:
//! 1. Critical chance = direction adjust × (critical factor / critical resist) × skill
//!    critical rate × [`CRITICAL_CHANCE`] + level-gap adjust, rolled against `[0, 1)`.
//! 2. Basic power = attack roll × weapon rate (players only) × hit power × (1 + attack × 1%).
//!    Hit power is `totalAtk × Effect@atk`.
//! 3. Critical power = attacker critical power, times the target-size multiplier for players.
//! 4. Combined power = physical and magical attack × skill factors / [`TYPE_ATTACK_CONST`],
//!    reduced by `typeDef / (typeDef + TYPE_DEFENCE_CONST)`.
//! 5. Defence = max(1, raw defence ^ [`DEFENCE_EXPONENT`] × (1 − ignore-defence rate)).
//! 6. Damage = basic × critical power × (1 + combined) / defence.

use tera_datacenter::{DamageType, NpcSize};

/// `Atk@adj*`: weapon attack multiplier, identical for every weapon type.
pub const WEAPON_ATTACK_RATE: f64 = 3.0;
/// `Atk@statRate`: share of the attack stat (power for players) added per point.
pub const ATTACK_STAT_RATE: f64 = 0.01;
/// `Def@adj*`: endurance multiplier, identical for every armor type.
pub const ENDURANCE_DEFENCE_RATE: f64 = 0.01;
/// Constant term added to the endurance part of player defence.
pub const ENDURANCE_DEFENCE_BASE: f64 = 0.5;
/// `Def@powAdjust`.
pub const DEFENCE_EXPONENT: f64 = 1.0;
/// `SkillDamageTypeConstant@skillDamageTypeAttackConst`.
pub const TYPE_ATTACK_CONST: f64 = 100_000.0;
/// `SkillDamageTypeConstant@skillDamageTypeDefenceConst` (GF ships the same value).
pub const TYPE_DEFENCE_CONST: f64 = 100_000.0;
/// `IgnoreDefence@maxIgnoreDefence`: lower bound of type defence after penetration.
pub const MAX_IGNORE_DEFENCE: f64 = 33_333.0;
/// Scale applied to the critical factor ratio.
pub const CRITICAL_CHANCE: f64 = 0.178;
/// Floor of critical power.
pub const MIN_CRITICAL_POWER: f64 = 0.1;
/// `LevelAdjust/Critical/WeakEnemy@pve` and `@pveMax`: bonus per level above the target.
pub const WEAK_ENEMY_CRITICAL: (f64, f64) = (0.015, 0.15);
/// `LevelAdjust/Critical/StrongEnemy@pve` and `@pveMax`: penalty per level below the target.
pub const STRONG_ENEMY_CRITICAL: (f64, f64) = (0.005, 0.15);

/// `Critical@player`, `npcLarge`, `npcMedium`, `npcSmall`: critical power multiplier by target
/// when the attacker is a player.
pub fn critical_size_rate(target: Target) -> f64 {
    match target {
        Target::Player => 0.7,
        Target::Npc(NpcSize::Large) => 0.9,
        Target::Npc(NpcSize::Medium | NpcSize::Small) => 1.0,
    }
}

/// Per-class `UserData` base stats from `assets/game/combat/class_stats.tsv`.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct ClassBase {
    /// `Stat@atk` (Power).
    pub power: f32,
    /// `Stat@def` (Endurance).
    pub endurance: f32,
    /// `Critical@str` (critical factor).
    pub critical_factor: f32,
    /// `Critical@res` (critical resist).
    pub critical_resist: f32,
    /// `Critical@powRate`.
    pub critical_power: f32,
    /// `Critical@physicalPowRate`.
    pub physical_critical_power: f32,
    /// `Critical@magicalPowRate`.
    pub magical_critical_power: f32,
    /// `PveCriticalAdjust` front, side and back when this class is hit.
    pub direction_adjust: [f64; 3],
}

const CLASS_STATS: &str = include_str!("../../../assets/game/combat/class_stats.tsv");

fn class_table() -> &'static [ClassBase] {
    static TABLE: std::sync::OnceLock<Vec<ClassBase>> = std::sync::OnceLock::new();
    TABLE.get_or_init(|| {
        let mut rows = Vec::new();
        for line in CLASS_STATS
            .lines()
            .skip(1)
            .filter(|line| !line.trim().is_empty())
        {
            let cells: Vec<&str> = line.split('\t').collect();
            let number = |index: usize| -> f32 {
                cells
                    .get(index)
                    .and_then(|cell| cell.trim().parse().ok())
                    .unwrap_or_else(|| {
                        panic!("class_stats.tsv: invalid column {index} in `{line}`")
                    })
            };
            let class: usize = number(0) as usize;
            assert_eq!(
                class,
                rows.len(),
                "class_stats.tsv rows must follow class IDs"
            );
            rows.push(ClassBase {
                power: number(2),
                endurance: number(3),
                critical_factor: number(4),
                critical_resist: number(5),
                critical_power: number(6),
                physical_critical_power: number(7),
                magical_critical_power: number(8),
                direction_adjust: [9, 10, 11].map(|index| f64::from(number(index))),
            });
        }
        rows
    })
}

pub fn class_base(class: i32) -> ClassBase {
    let table = class_table();
    usize::try_from(class)
        .ok()
        .and_then(|index| table.get(index))
        .copied()
        .unwrap_or(table[0])
}

/// The `NpcData` `Critical` and `CriticalAdjust` used by most templates. GF strips the
/// per-template values, so this is the default for every NPC.
pub const NPC_CRITICAL_FACTOR: f32 = 30.0;
pub const NPC_CRITICAL_RESIST: f32 = 180.0;
pub const NPC_CRITICAL_POWER: f32 = 1.5;
pub const NPC_DIRECTION_ADJUST: [f64; 3] = [1.0, 1.2, 1.6];

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Target {
    Player,
    Npc(NpcSize),
}

/// Side of the defender that the attacker stands on.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Direction {
    Front,
    Side,
    Back,
}

impl Direction {
    /// Direction from the defender's heading (TERA units, 65536 per turn) to the attacker.
    /// Quadrants of 90° are an emulator assumption.
    pub fn from_positions(defender: [f32; 3], heading: i16, attacker: [f32; 3]) -> Self {
        let dx = attacker[0] - defender[0];
        let dy = attacker[1] - defender[1];
        if dx.abs() < f32::EPSILON && dy.abs() < f32::EPSILON {
            return Self::Front;
        }
        let facing = f32::from(heading) * std::f32::consts::PI / 32_768.0;
        let mut angle = (dy.atan2(dx) - facing).abs() % std::f32::consts::TAU;
        if angle > std::f32::consts::PI {
            angle = std::f32::consts::TAU - angle;
        }
        if angle <= std::f32::consts::FRAC_PI_4 {
            Self::Front
        } else if angle >= 3.0 * std::f32::consts::FRAC_PI_4 {
            Self::Back
        } else {
            Self::Side
        }
    }

    fn index(self) -> usize {
        match self {
            Self::Front => 0,
            Self::Side => 1,
            Self::Back => 2,
        }
    }
}

#[derive(Clone, Copy, Debug)]
pub enum AttackerKind {
    /// Summed weapon attack range from equipment.
    Player {
        min_attack: i32,
        max_attack: i32,
    },
    Npc,
}

#[derive(Clone, Copy, Debug)]
pub struct Attacker {
    pub kind: AttackerKind,
    pub level: i32,
    /// Power for players, `Stat@atk` for NPCs.
    pub attack: f64,
    pub critical_factor: f64,
    pub critical_power: f64,
    pub physical_critical_power: f64,
    pub magical_critical_power: f64,
    pub physical_attack: f64,
    pub magical_attack: f64,
}

impl Attacker {
    pub fn player(class: i32, level: i32, min_attack: i32, max_attack: i32, power: i32) -> Self {
        let base = class_base(class);
        Self {
            kind: AttackerKind::Player {
                min_attack: min_attack.max(0),
                max_attack: max_attack.max(min_attack).max(0),
            },
            level,
            attack: f64::from(base.power) + f64::from(power),
            critical_factor: f64::from(base.critical_factor),
            critical_power: f64::from(base.critical_power),
            physical_critical_power: f64::from(base.physical_critical_power),
            magical_critical_power: f64::from(base.magical_critical_power),
            physical_attack: 0.0,
            magical_attack: 0.0,
        }
    }

    pub fn npc(level: i32, attack: f32) -> Self {
        Self {
            kind: AttackerKind::Npc,
            level,
            attack: f64::from(attack),
            critical_factor: f64::from(NPC_CRITICAL_FACTOR),
            critical_power: f64::from(NPC_CRITICAL_POWER),
            physical_critical_power: 1.0,
            magical_critical_power: 1.0,
            physical_attack: 0.0,
            magical_attack: 0.0,
        }
    }

    fn is_player(&self) -> bool {
        matches!(self.kind, AttackerKind::Player { .. })
    }
}

#[derive(Clone, Copy, Debug)]
pub enum DefenderKind {
    Player { endurance: f64, gear_defence: i32 },
    Npc { defence: f64, size: NpcSize },
}

#[derive(Clone, Copy, Debug)]
pub struct Defender {
    pub kind: DefenderKind,
    pub level: i32,
    pub critical_resist: f64,
    pub direction_adjust: [f64; 3],
    pub physical_defence: f64,
    pub magical_defence: f64,
}

impl Defender {
    pub fn player(class: i32, level: i32, gear_defence: i32, endurance_bonus: i32) -> Self {
        let base = class_base(class);
        Self {
            kind: DefenderKind::Player {
                endurance: f64::from(base.endurance) + f64::from(endurance_bonus),
                gear_defence: gear_defence.max(0),
            },
            level,
            critical_resist: f64::from(base.critical_resist),
            direction_adjust: base.direction_adjust,
            physical_defence: 0.0,
            magical_defence: 0.0,
        }
    }

    pub fn npc(level: i32, defence: f32, size: NpcSize) -> Self {
        Self {
            kind: DefenderKind::Npc {
                defence: f64::from(defence),
                size,
            },
            level,
            critical_resist: f64::from(NPC_CRITICAL_RESIST),
            direction_adjust: NPC_DIRECTION_ADJUST,
            physical_defence: 0.0,
            magical_defence: 0.0,
        }
    }

    fn target(&self) -> Target {
        match self.kind {
            DefenderKind::Player { .. } => Target::Player,
            DefenderKind::Npc { size, .. } => Target::Npc(size),
        }
    }
}

#[derive(Clone, Copy, Debug)]
pub struct Hit {
    /// `totalAtk × Effect@atk`.
    pub power: f64,
    pub physical_factor: f64,
    pub magical_factor: f64,
    pub damage_type: DamageType,
    pub ignore_defence_rate: f64,
    /// `Property@criticalRate` (1 when absent).
    pub critical_rate: f64,
    pub direction: Direction,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Outcome {
    pub amount: i64,
    pub critical: bool,
}

/// Uniform random source. [`SplitMix`] is the production implementation.
pub trait Roll {
    /// Value in `[0, 1)`.
    fn unit(&mut self) -> f64;

    /// Integer in `[min, max]`.
    fn between(&mut self, min: i32, max: i32) -> i32 {
        if max <= min {
            return min;
        }
        let span = f64::from(max - min + 1);
        min + (self.unit() * span).floor().min(span - 1.0) as i32
    }
}

pub struct SplitMix(pub u64);

impl Roll for SplitMix {
    fn unit(&mut self) -> f64 {
        self.0 = self.0.wrapping_add(0x9E37_79B9_7F4A_7C15);
        let mut z = self.0;
        z = (z ^ (z >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
        z = (z ^ (z >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
        z ^= z >> 31;
        (z >> 11) as f64 / (1u64 << 53) as f64
    }
}

pub fn critical_chance(attacker: &Attacker, defender: &Defender, hit: &Hit) -> f64 {
    let ratio = if defender.critical_resist > 0.0 {
        attacker.critical_factor / defender.critical_resist
    } else {
        0.0
    };
    let base = defender.direction_adjust[hit.direction.index()]
        * ratio
        * hit.critical_rate
        * CRITICAL_CHANCE;
    base + level_adjust(attacker, defender)
}

/// Players gain critical chance against lower-level NPCs and lose it against higher-level ones.
/// The penalty sign for higher-level targets is inferred from the table names.
fn level_adjust(attacker: &Attacker, defender: &Defender) -> f64 {
    if !attacker.is_player() || matches!(defender.kind, DefenderKind::Player { .. }) {
        return 0.0;
    }
    let gap = f64::from(attacker.level - defender.level);
    if gap > 0.0 {
        (gap * WEAK_ENEMY_CRITICAL.0).min(WEAK_ENEMY_CRITICAL.1)
    } else if gap < 0.0 {
        -(-gap * STRONG_ENEMY_CRITICAL.0).min(STRONG_ENEMY_CRITICAL.1)
    } else {
        0.0
    }
}

fn critical_power(attacker: &Attacker, defender: &Defender, critical: bool) -> f64 {
    if !critical {
        return 1.0;
    }
    let mut power = attacker.critical_power;
    if attacker.is_player() {
        power *= critical_size_rate(defender.target());
    }
    if power <= 0.0 {
        MIN_CRITICAL_POWER
    } else {
        power
    }
}

fn basic_power(attacker: &Attacker, hit: &Hit, roll: &mut impl Roll) -> f64 {
    let weapon = match attacker.kind {
        AttackerKind::Player {
            min_attack,
            max_attack,
        } => f64::from(roll.between(min_attack, max_attack)) * WEAPON_ATTACK_RATE,
        AttackerKind::Npc => 1.0,
    };
    weapon * hit.power * (1.0 + attacker.attack * ATTACK_STAT_RATE)
}

fn combined_power(
    attacker: &Attacker,
    defender: &Defender,
    hit: &Hit,
    critical: f64,
    crit: bool,
) -> f64 {
    let attack = attacker.magical_attack * hit.magical_factor
        + attacker.physical_attack * hit.physical_factor;
    let (type_power, type_defence) = match hit.damage_type {
        DamageType::Physical => (attacker.physical_critical_power, defender.physical_defence),
        DamageType::Magical => (attacker.magical_critical_power, defender.magical_defence),
        DamageType::None => (1.0, 0.0),
    };
    let type_power = if crit { type_power.max(1.0) } else { 1.0 };
    let type_defence = type_defence.max(-MAX_IGNORE_DEFENCE);
    (attack * type_power / critical / TYPE_ATTACK_CONST)
        * (1.0 - type_defence / (type_defence + TYPE_DEFENCE_CONST))
}

pub fn defence(defender: &Defender, ignore_defence_rate: f64) -> f64 {
    let raw = match defender.kind {
        DefenderKind::Player {
            endurance,
            gear_defence,
        } => {
            (endurance * ENDURANCE_DEFENCE_RATE + ENDURANCE_DEFENCE_BASE)
                * (f64::from(gear_defence) + 1.0)
        }
        DefenderKind::Npc { defence, .. } => defence,
    };
    let basic = raw.max(0.0).powf(DEFENCE_EXPONENT).max(1.0);
    (basic * (1.0 - ignore_defence_rate.clamp(0.0, 1.0))).max(1.0)
}

/// Damage of one hit. A hit without power deals no damage, as on the reference server.
pub fn resolve(
    attacker: &Attacker,
    defender: &Defender,
    hit: &Hit,
    roll: &mut impl Roll,
) -> Outcome {
    if hit.power <= 0.0 {
        return Outcome {
            amount: 0,
            critical: false,
        };
    }
    let critical = critical_chance(attacker, defender, hit) > roll.unit();
    let critical_rate = critical_power(attacker, defender, critical);
    let basic = basic_power(attacker, hit, roll);
    let combined = combined_power(attacker, defender, hit, critical_rate, critical);
    let total = basic * critical_rate * (1.0 + combined);
    let amount = (total / defence(defender, hit.ignore_defence_rate)).floor();
    Outcome {
        amount: if amount.is_finite() {
            (amount as i64).max(1)
        } else {
            1
        },
        critical,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    struct Fixed(Vec<f64>);

    impl Roll for Fixed {
        fn unit(&mut self) -> f64 {
            if self.0.len() > 1 {
                self.0.remove(0)
            } else {
                self.0[0]
            }
        }
    }

    fn hit(power: f64, direction: Direction) -> Hit {
        Hit {
            power,
            physical_factor: 1.2,
            magical_factor: 0.3,
            damage_type: DamageType::Physical,
            ignore_defence_rate: 0.0,
            critical_rate: 1.0,
            direction,
        }
    }

    #[test]
    fn warrior_combo_against_varkas_matches_the_reference_order_of_magnitude() {
        // Level 3 Warrior with a 38-attack dual sword and Combo Attack 01
        // (`totalAtk` 8.7556 × `Effect@atk` 0.5) against Varkas (def 30.24, level 2).
        let warrior = Attacker::player(0, 3, 38, 38, 0);
        let varkas = Defender::npc(2, 30.24, NpcSize::Medium);
        let normal = resolve(
            &warrior,
            &varkas,
            &hit(8.7556 * 0.5, Direction::Front),
            &mut Fixed(vec![0.99]),
        );
        // 38 × 3 × (8.7556 × 0.5) × 1.58 / 30.24 = 26.07
        assert_eq!(
            normal,
            Outcome {
                amount: 26,
                critical: false
            }
        );
        let critical = resolve(
            &warrior,
            &varkas,
            &hit(8.7556 * 0.5, Direction::Front),
            &mut Fixed(vec![0.0]),
        );
        assert_eq!(
            critical,
            Outcome {
                amount: 52,
                critical: true
            }
        );
    }

    #[test]
    fn critical_chance_uses_direction_ratio_and_level_gap() {
        let warrior = Attacker::player(0, 3, 38, 38, 0);
        let varkas = Defender::npc(2, 30.24, NpcSize::Medium);
        let front = critical_chance(&warrior, &varkas, &hit(1.0, Direction::Front));
        let back = critical_chance(&warrior, &varkas, &hit(1.0, Direction::Back));
        let ratio = 52.0 / 180.0 * CRITICAL_CHANCE;
        assert!((front - (ratio + 0.015)).abs() < 1e-9);
        assert!((back - (1.6 * ratio + 0.015)).abs() < 1e-9);
    }

    #[test]
    fn npc_hits_use_npc_attack_and_player_endurance_defence() {
        // Varkas `Stat@atk` 70 with a `totalAtk` 3393.57 hit against a Warrior wearing 88 defence.
        let varkas = Attacker::npc(2, 70.0);
        let warrior = Defender::player(0, 3, 88, 0);
        assert!((defence(&warrior, 0.0) - 1.3 * 89.0).abs() < 1e-9);
        let outcome = resolve(
            &varkas,
            &warrior,
            &hit(3393.57, Direction::Front),
            &mut Fixed(vec![0.99]),
        );
        // 3393.57 × 1.7 / 115.7 = 49.86
        assert_eq!(
            outcome,
            Outcome {
                amount: 49,
                critical: false
            }
        );
    }

    #[test]
    fn powerless_hits_and_directions() {
        let warrior = Attacker::player(0, 1, 10, 20, 0);
        let npc = Defender::npc(1, 10.0, NpcSize::Small);
        assert_eq!(
            resolve(
                &warrior,
                &npc,
                &hit(0.0, Direction::Front),
                &mut SplitMix(1)
            )
            .amount,
            0
        );
        assert_eq!(
            Direction::from_positions([0.0; 3], 0, [100.0, 0.0, 0.0]),
            Direction::Front
        );
        assert_eq!(
            Direction::from_positions([0.0; 3], 0, [-100.0, 0.0, 0.0]),
            Direction::Back
        );
        assert_eq!(
            Direction::from_positions([0.0; 3], 0, [0.0, 100.0, 0.0]),
            Direction::Side
        );
        assert_eq!(class_base(99), class_base(0));
    }
}
