// SPDX-License-Identifier: AGPL-3.0-only
use parking_lot::Mutex;

use std::{
    cmp::Reverse,
    collections::{BinaryHeap, HashMap, HashSet},
    f32::consts::PI,
    io,
    sync::{
        Arc,
        atomic::{AtomicU64, Ordering},
    },
    time::{Duration, Instant},
};

mod combat;
mod combat_ai;
mod debug;
mod events;
mod fights;
mod movement;
mod perception;
mod spawn;

use combat::ActiveNpcAttack;
#[cfg(test)]
use combat::NpcImpact;
use debug::debug_passive;
pub use debug::toggle_debug_passive;

use tera_assets::constant;
use tera_datacenter::RuntimeCatalog;
use tera_datacenter::{EncounterSpawn, NpcAttackSkill, NpcLootBag, NpcTemplate, QuestNpc};
use tera_protocol::{packets::*, wire::Packet};

use crate::{
    fallbacks::Usage,
    online::{Online, Players, game_id},
};

pub const GOLD_ITEM_ID: u32 = 20_000_000;
pub(crate) enum NpcStatus {
    Peace = 0,
    Caution = 1,
    Combat = 2,
    Return = 3,
    Dead = 4,
}

impl NpcStatus {
    pub(crate) fn encode(self, game_id: u64, hp_level: i32, target: u64) -> io::Result<Vec<u8>> {
        S_NPC_STATUS {
            GameId: game_id,
            HpLevel: hp_level,
            Target: target,
            Status: self as i32,
            ..Default::default()
        }
        .encode()
    }
}

/// Gap left between an NPC and its target when root motion is shortened to reach it.
const ROOT_MOTION_STOP_SHORT: f32 = 40.0;
/// Height difference a projectile still treats as the same level: the aim point sits on the
/// target's body while NPC positions are at its feet.
const PROJECTILE_HEIGHT_TOLERANCE: f32 = 200.0;
static NEXT_WORLD_NPC_ID: AtomicU64 = AtomicU64::new(0x0000_A000_0000_0001);
static NEXT_DROP_ID: AtomicU64 = AtomicU64::new(0x0000_D000_0000_0001);

pub type WorldNpcs = Arc<Mutex<NpcRegistry>>;

#[derive(Clone, Copy, PartialEq, Eq, Hash)]
pub enum WorldSpace {
    Shared(i32),
    Solo(i32, i32),
}

impl WorldSpace {
    pub fn for_player(online: &Online, zone: i32, char_id: i32) -> Self {
        if online.solo_zones.contains(&zone) {
            Self::Solo(zone, char_id)
        } else {
            Self::Shared(zone)
        }
    }

    pub fn zone_id(self) -> i32 {
        match self {
            Self::Shared(zone) | Self::Solo(zone, _) => zone,
        }
    }

    pub(crate) fn contains_player(self, player_id: i32, player_zone: i32) -> bool {
        match self {
            Self::Shared(zone) => player_zone == zone,
            Self::Solo(zone, owner) => player_zone == zone && player_id == owner,
        }
    }
}

pub struct SpawnedNpc {
    pub game_id: u64,
    pub space: WorldSpace,
    pub template: NpcTemplate,
    pub attack_skills: Vec<NpcAttackSkill>,
    pub spawn_xyz: [f32; 3],
    pub spawn_heading: i16,
    pub xyz: [f32; 3],
    pub heading: i16,
    pub hp: i64,
    pub max_hp: i64,
    pub alive: bool,
    pub passive: bool,
    patrol_points: Vec<[f32; 3]>,
    patrol_index: usize,
    next_patrol_at: Option<Instant>,
    next_balloon_at: Option<Instant>,
    /// Destination of the current peace-state random move.
    wander_target: Option<[f32; 3]>,
    wander_rng: crate::damage::SplitMix,
    pub alert_target: Option<i32>,
    /// Walking back to the spawn point after losing the target (FSM return state).
    returning: bool,
    /// The NPC ignores perception until this time after it becomes visible, so the client can
    /// finish loading its model before movement and combat packets arrive.
    engage_after: Option<Instant>,
    pub aggro_target: Option<i32>,
    pub active_attack: Option<ActiveNpcAttack>,
    pub air_reaction_until: Option<Instant>,
    pub next_attack_at: Option<Instant>,
    combat_ai: combat_ai::CombatAiState,
    /// Number of attacks started; rotates through the skills in range.
    attacks_started: usize,
    pub respawn_at: Option<Instant>,
    encounter: Option<(EncounterSpawn, tokio::time::Instant)>,
    work_origin: Option<(i32, [f32; 3])>,
    /// Abnormalities a scripted event put on the NPC, with their end.
    abnormalities: Vec<(u32, Instant)>,
    /// Event territory whose `spawn` step created the NPC; it does not respawn.
    event_territory: Option<u32>,
    /// Health-threshold events this life of the NPC already started.
    hp_events_fired: Vec<usize>,
    /// The NPC this one fights (guards and companions against monsters, and back).
    npc_target: Option<u64>,
    /// The last player who hit the NPC, credited when another NPC lands the killing blow.
    last_player_attacker: Option<i32>,
}

impl SpawnedNpc {
    fn hit_bodies(&self) -> impl Iterator<Item = ([f32; 3], f32, f32)> + '_ {
        let heading = f32::from(self.heading) * (PI / 32_768.0);
        self.template
            .hit_cylinders
            .iter()
            .map(move |body| {
                let (y, x) = (heading + body.angle.to_radians()).sin_cos();
                (
                    [
                        self.xyz[0] + x * body.distance,
                        self.xyz[1] + y * body.distance,
                        self.xyz[2] + body.z,
                    ],
                    body.radius,
                    body.height,
                )
            })
            .chain(
                self.template
                    .hit_cylinders
                    .is_empty()
                    .then_some((self.xyz, 0.0, 0.0)),
            )
    }

    fn broadcast(&self, online: &Online, frame: &[u8]) {
        broadcast_npc_viewers(online, self.space, self.game_id, None, frame);
    }

    fn broadcast_status(&self, online: &Online, status: NpcStatus, target: u64) {
        if let Ok(frame) = status.encode(self.game_id, i32::from(self.hp_level()), target) {
            self.broadcast(online, &frame);
        }
    }

    pub fn hp_level(&self) -> i16 {
        if self.max_hp <= 0 || self.hp <= 0 {
            return 0;
        }
        ((self.hp * 5 + self.max_hp - 1) / self.max_hp).clamp(1, 5) as i16
    }

    pub fn can_be_attacked(&self) -> bool {
        !self.template.is_villager
    }
}

/// Active NPC attack interrupted by death so the client cancels its animation and telegraph.
#[derive(Clone, Copy)]
pub struct CancelledNpcAttack {
    pub skill_id: u64,
    pub action_id: u32,
    pub heading: i16,
}

/// Air reaction (knockup / aerial chain) started on a living NPC.
#[derive(Clone, Copy)]
pub struct AppliedAirReaction {
    pub reaction_skill_id: u64,
    pub reaction_id: u32,
    pub reaction_xyz: [f32; 3],
    pub reaction_heading: i16,
    pub chain: bool,
}

pub struct DamageResult {
    pub npc_id: u64,
    pub template: NpcTemplate,
    pub xyz: [f32; 3],
    pub hp: i64,
    pub max_hp: i64,
    pub applied_damage: i64,
    pub killed: bool,
    pub newly_aggroed: bool,
    pub aggro_target_game_id: u64,
    pub cancelled_attack: Option<CancelledNpcAttack>,
}

#[derive(Clone)]
pub struct LootDrop {
    pub game_id: u64,
    pub space: WorldSpace,
    pub item_id: u32,
    pub amount: i32,
    pub xyz: [f32; 3],
    pub owner_char_id: i32,
    pub owner_game_id: u64,
    pub reserved_until: Instant,
    pub expires_at: Instant,
}

#[derive(Default)]
pub struct NpcRegistry {
    initialized_spaces: HashSet<WorldSpace>,
    npcs: HashMap<u64, SpawnedNpc>,
    drops: HashMap<u64, LootDrop>,
    next_action_id: u32,
    next_hit_id: u32,
    rng_state: u64,
    impact_deadlines: Option<BinaryHeap<Reverse<ImpactDeadline>>>,
    catalog: Option<Arc<RuntimeCatalog>>,
    events: events::EventRuntime,
    npc_hits: Vec<fights::PendingNpcHit>,
}

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
struct ImpactDeadline {
    at: Instant,
    npc_id: u64,
    action_id: u32,
}

pub struct VisibleWorldNpc {
    pub game_id: u64,
    pub npc: QuestNpc,
    pub xyz: [f32; 3],
    pub is_villager: bool,
    pub packet: S_SPAWN_NPC,
}

#[derive(Default)]
pub struct NpcVisibility {
    pub spawned: Vec<VisibleWorldNpc>,
    pub despawned: Vec<(u64, [f32; 3])>,
    pub next_encounter_spawn: Option<tokio::time::Instant>,
}

impl NpcRegistry {
    fn next_rand(&mut self) -> u64 {
        let mut x = if self.rng_state == 0 {
            0x9e37_79b9_7f4a_7c15
        } else {
            self.rng_state
        };
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        self.rng_state = x;
        x
    }

    pub fn unit_roll(&mut self) -> f32 {
        (self.next_rand() >> 40) as f32 / 16_777_216.0
    }

    pub fn has_aggro_on(&self, char_id: i32) -> bool {
        self.npcs
            .values()
            .any(|npc| npc.alive && npc.aggro_target == Some(char_id))
    }

    pub fn npc_hp(&self, space: WorldSpace, npc_id: u64) -> Option<(i64, i64, bool)> {
        let npc = self.npcs.get(&npc_id)?;
        (npc.space == space && npc.alive).then_some((npc.hp, npc.max_hp, npc.can_be_attacked()))
    }

    pub fn npc_key(&self, space: WorldSpace, npc_id: u64) -> Option<QuestNpc> {
        let npc = self.npcs.get(&npc_id)?;
        (npc.space == space && npc.alive).then_some(npc.template.key)
    }

    /// Game ID of the player the NPC is fighting, or 0.
    pub fn npc_target_game_id(&self, space: WorldSpace, npc_id: u64) -> u64 {
        self.npcs
            .get(&npc_id)
            .filter(|npc| npc.space == space)
            .and_then(|npc| npc.aggro_target)
            .map_or(0, game_id)
    }

    pub fn npc_position(&self, space: WorldSpace, npc_id: u64) -> Option<[f32; 3]> {
        let npc = self.npcs.get(&npc_id)?;
        (npc.space == space && npc.alive).then_some(npc.xyz)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn find_targets(
        &self,
        space: WorldSpace,
        visible: &HashSet<u64>,
        origin: [f32; 3],
        heading: i16,
        range: f32,
        angle_deg: f32,
        max_targets: usize,
        explicit_target: u64,
        explicit_locked: bool,
        explicit_only: bool,
    ) -> Vec<u64> {
        let range = if range > 0.0 { range } else { 220.0 };
        let range_sq = range * range;
        if explicit_target != 0
            && visible.contains(&explicit_target)
            && let Some(npc) = self.npcs.get(&explicit_target)
            && npc.space == space
            && npc.alive
            && npc.can_be_attacked()
            // The allowance for the target's body and movement grows with the area, so a
            // contact-sized area does not reach a target the skill's main hit would.
            && (explicit_locked
                || npc.hit_bodies().any(|(center, radius, height)| {
                    let horizontal = dist_sq_2d(center, origin).sqrt();
                    let vertical = origin[2] - origin[2].clamp(center[2], center[2] + height);
                    (horizontal - radius).max(0.0).powi(2) + vertical.powi(2)
                        <= (range + range.min(80.0)).powi(2)
                }))
        {
            return vec![explicit_target];
        }
        if explicit_only {
            return Vec::new();
        }
        let rad = f32::from(heading) * (PI / 32_768.0);
        let (fx, fy) = (rad.cos(), rad.sin());
        let half_cos = if angle_deg > 0.0 && angle_deg < 359.0 {
            Some((angle_deg.to_radians() * 0.5).cos())
        } else {
            None
        };
        let mut hits: Vec<(f32, u64)> = self
            .npcs
            .values()
            .filter(|npc| {
                npc.space == space
                    && npc.alive
                    && npc.can_be_attacked()
                    && visible.contains(&npc.game_id)
            })
            .filter_map(|npc| {
                npc.hit_bodies()
                    .filter_map(|(center, body_radius, height)| {
                        let dx = center[0] - origin[0];
                        let dy = center[1] - origin[1];
                        let vertical = origin[2] - origin[2].clamp(center[2], center[2] + height);
                        let horizontal = dx.hypot(dy);
                        let d2 = (horizontal - body_radius).max(0.0).powi(2) + vertical.powi(2);
                        if d2 > range_sq {
                            return None;
                        }
                        if let Some(min_cos) = half_cos
                            && horizontal > body_radius.max(1.0)
                        {
                            let spread = (body_radius / horizontal).asin();
                            let half_angle = min_cos.acos() + spread;
                            if half_angle < PI
                                && (dx * fx + dy * fy) / horizontal < half_angle.cos()
                            {
                                return None;
                            }
                        }
                        Some(d2)
                    })
                    .min_by(f32::total_cmp)
                    .map(|d2| (d2, npc.game_id))
            })
            .collect();
        hits.sort_by(|(a, _), (b, _)| a.total_cmp(b));
        hits.into_iter()
            .map(|(_, id)| id)
            .take(max_targets.max(1))
            .collect()
    }

    /// The first attackable NPC a projectile meets on its way from `origin` along the
    /// horizontal direction `dir` (unit length) over `length` units, and how far it flew.
    /// `radius` is the projectile's own radius plus an allowance for the target's body.
    pub fn projectile_target(
        &self,
        space: WorldSpace,
        visible: &HashSet<u64>,
        origin: [f32; 3],
        dir: [f32; 2],
        length: f32,
        radius: f32,
    ) -> Option<(u64, f32)> {
        self.projectile_targets(space, visible, origin, dir, length, radius, 1)
            .into_iter()
            .next()
    }

    /// Attackable visible NPCs hit by a projectile travelling from `origin` along unit horizontal
    /// direction `dir` over `length` units, ordered nearest first.
    #[allow(clippy::too_many_arguments)]
    pub fn projectile_targets(
        &self,
        space: WorldSpace,
        visible: &HashSet<u64>,
        origin: [f32; 3],
        dir: [f32; 2],
        length: f32,
        radius: f32,
        max_targets: usize,
    ) -> Vec<(u64, f32)> {
        let mut hits: Vec<(u64, f32)> = self
            .npcs
            .values()
            .filter(|npc| {
                npc.space == space
                    && npc.alive
                    && npc.can_be_attacked()
                    && visible.contains(&npc.game_id)
                    && (npc.xyz[2] - origin[2]).abs() <= PROJECTILE_HEIGHT_TOLERANCE
            })
            .filter_map(|npc| {
                let dx = npc.xyz[0] - origin[0];
                let dy = npc.xyz[1] - origin[1];
                let along = dx * dir[0] + dy * dir[1];
                let side = dx * dir[1] - dy * dir[0];
                (along >= -radius && along <= length + radius && side.abs() <= radius)
                    .then_some((npc.game_id, along.max(0.0)))
            })
            .collect();
        hits.sort_by(|(_, a), (_, b)| a.total_cmp(b));
        hits.truncate(max_targets);
        hits
    }

    /// Combat stats of an attackable NPC and the side the attacker stands on. `None` when the
    /// catalog has no authored defence for it.
    pub fn defender(
        &self,
        space: WorldSpace,
        npc_id: u64,
        attacker: [f32; 3],
    ) -> Option<(crate::damage::Defender, crate::damage::Direction)> {
        let npc = self.npcs.get(&npc_id)?;
        if npc.space != space || !npc.alive || npc.template.defence <= 0.0 {
            return None;
        }
        Some((
            crate::damage::Defender::npc(
                npc.template.key.hunting_zone_id,
                npc.template.key.template_id,
                npc.template.level,
                npc.template.defence,
                npc.template.size,
            ),
            crate::damage::Direction::from_positions(npc.xyz, npc.heading, attacker),
        ))
    }

    pub fn apply_damage(
        &mut self,
        space: WorldSpace,
        npc_id: u64,
        attacker_char_id: i32,
        damage: i64,
    ) -> Option<DamageResult> {
        let npc = self.npcs.get_mut(&npc_id)?;
        if npc.space != space || !npc.alive || !npc.can_be_attacked() {
            return None;
        }
        let now = Instant::now();
        // A scripted invincibility (the Argon Predator's argon spike phase) blocks the damage
        // but the hit still draws the NPC's attention.
        let immune = self
            .catalog
            .as_deref()
            .is_some_and(|catalog| npc.immune(now, catalog));
        let applied_damage = if immune { 0 } else { damage.max(1).min(npc.hp) };
        npc.last_player_attacker = Some(attacker_char_id);
        npc.hp -= applied_damage;
        let killed = npc.hp == 0;
        // Ambient spawns are only non-aggressive: like any monster without
        // `isAggressiveMonster`, they fight back once attacked.
        let engages = !debug_passive(npc.template.key);
        let newly_aggroed = !killed && engages && npc.aggro_target != Some(attacker_char_id);
        let mut cancelled_attack = None;
        if killed {
            cancelled_attack = npc.die(now);
        } else if engages {
            npc.aggro_target = Some(attacker_char_id);
            npc.returning = false;
        }
        let aggro_target_game_id = npc.aggro_target.map_or(0, game_id);
        let result = DamageResult {
            npc_id,
            template: npc.template.clone(),
            xyz: npc.xyz,
            hp: npc.hp,
            max_hp: npc.max_hp,
            applied_damage,
            killed,
            newly_aggroed,
            aggro_target_game_id,
            cancelled_attack,
        };
        if applied_damage > 0 {
            self.check_hp_triggers(npc_id);
        }
        self.forget_if_scripted(npc_id);
        Some(result)
    }

    pub fn apply_air_reaction(
        &mut self,
        space: WorldSpace,
        npc_id: u64,
        attacker_xyz: [f32; 3],
        rule: tera_assets::SkillAirReaction,
    ) -> Option<AppliedAirReaction> {
        let npc = self.npcs.get_mut(&npc_id)?;
        if npc.space != space || !npc.alive || !npc.can_be_attacked() {
            return None;
        }
        let reaction_id = tera_assets::npc_air_reaction_id(
            npc.template.key.hunting_zone_id,
            npc.template.key.template_id,
        )?;
        let now = Instant::now();
        let was_airborne = npc.air_reaction_until.is_some_and(|until| until > now);
        if !was_airborne && !rule.can_start {
            return None;
        }
        let duration_ms = if was_airborne {
            rule.duration_ms
        } else {
            rule.first_duration_ms
        };
        let hold_ms = if duration_ms > 0 { duration_ms } else { 150 };
        npc.active_attack = None;
        npc.air_reaction_until = Some(now + Duration::from_millis(u64::from(hold_ms)));
        let dx = attacker_xyz[0] - npc.xyz[0];
        let dy = attacker_xyz[1] - npc.xyz[1];
        let reaction_heading = if dx * dx + dy * dy > 1.0 {
            (dy.atan2(dx) * (32_768.0 / PI)).round() as i16
        } else {
            npc.heading
        };
        npc.heading = reaction_heading;
        self.next_hit_id = self.next_hit_id.wrapping_add(1).max(1);
        Some(AppliedAirReaction {
            reaction_skill_id: (1u64 << 32) | (2u64 << 28) | u64::from(reaction_id),
            reaction_id: self.next_hit_id,
            reaction_xyz: npc.xyz,
            reaction_heading,
            chain: was_airborne,
        })
    }

    pub fn spawn_loot(
        &mut self,
        space: WorldSpace,
        source_npc: u64,
        xyz: [f32; 3],
        killer_char_id: i32,
        killer_name: &str,
        template: &NpcTemplate,
    ) -> io::Result<Vec<Vec<u8>>> {
        let mut to_spawn: Vec<(u32, i32, [f32; 3])> = Vec::new();
        if let Some(rules) = &template.loot {
            for rule in rules {
                if rule.item_id == 0 || rule.min_amount <= 0 || rule.max_amount < rule.min_amount {
                    continue;
                }
                let roll = (self.next_rand() % 10_000) as u32;
                if roll >= rule.chance_basis_points {
                    continue;
                }
                let span = (rule.max_amount - rule.min_amount + 1) as u64;
                let amount = rule.min_amount + (self.next_rand() % span) as i32;
                to_spawn.push((rule.item_id, amount, [xyz[0] + 20.0, xyz[1], xyz[2]]));
            }
        } else {
            let rolled = roll_loot_bags(&template.loot_bags, || self.next_rand());
            for (index, (item_id, amount)) in rolled.into_iter().enumerate() {
                // Spread the drops around the corpse so they do not stack on one spot.
                let angle = index as f32 * 1.8;
                let offset = [
                    xyz[0] + 24.0 * angle.cos(),
                    xyz[1] + 24.0 * angle.sin(),
                    xyz[2],
                ];
                to_spawn.push((item_id, amount, offset));
            }
        }
        let now = Instant::now();
        let owner_gid = game_id(killer_char_id);
        let mut frames = Vec::with_capacity(to_spawn.len());
        for (item_id, amount, pos) in to_spawn {
            let drop_id = NEXT_DROP_ID.fetch_add(1, Ordering::Relaxed);
            self.drops.insert(
                drop_id,
                LootDrop {
                    game_id: drop_id,
                    space,
                    item_id,
                    amount,
                    xyz: pos,
                    owner_char_id: killer_char_id,
                    owner_game_id: owner_gid,
                    reserved_until: now + Duration::from_secs_f64(constant("loot_ownership_sec")),
                    expires_at: now + Duration::from_secs_f64(constant("loot_despawn_sec")),
                },
            );
            frames.push(
                S_SPAWN_DROPITEM {
                    Owners: vec![DropItemOwner {
                        PlayerId: killer_char_id as u32,
                    }],
                    OwnerName: killer_name.to_string(),
                    GameId: drop_id,
                    X: pos[0],
                    Y: pos[1],
                    Z: pos[2],
                    Item: item_id,
                    Amount: amount,
                    Expiry: 60_000,
                    Explode: true,
                    Source: source_npc,
                    ..Default::default()
                }
                .encode()?,
            );
        }
        Ok(frames)
    }

    pub fn claim_drop(
        &mut self,
        space: WorldSpace,
        drop_id: u64,
        looter_char_id: i32,
        looter_xyz: [f32; 3],
    ) -> Option<LootDrop> {
        let drop = self.drops.get(&drop_id)?;
        if drop.space != space
            || dist_sq_3d(drop.xyz, looter_xyz) > (constant("loot_distance") as f32).powi(2)
        {
            return None;
        }
        if drop.owner_char_id != looter_char_id && Instant::now() < drop.reserved_until {
            return None;
        }
        self.drops.remove(&drop_id)
    }

    /// Puts back a drop whose pickup failed (full bag, storage error), so it can still be
    /// looted. A claimed drop is out of the registry while its grant runs, which keeps a
    /// second looter from taking it at the same time.
    pub fn restore_drop(&mut self, drop: LootDrop) {
        self.drops.entry(drop.game_id).or_insert(drop);
    }

    pub fn cleanup_solo(&mut self, char_id: i32) {
        self.initialized_spaces
            .retain(|space| !matches!(space, WorldSpace::Solo(_, owner) if *owner == char_id));
        self.npcs
            .retain(|_, npc| !matches!(npc.space, WorldSpace::Solo(_, owner) if owner == char_id));
        self.drops.retain(
            |_, drop| !matches!(drop.space, WorldSpace::Solo(_, owner) if owner == char_id),
        );
        self.events
            .forget_spaces(|space| matches!(space, WorldSpace::Solo(_, owner) if owner == char_id));
    }

    /// Out-of-combat recovery. HP follows `UserHpRecovery` (a fraction of maximum HP per
    /// interval). Mana follows the class profile on each user heartbeat.
    pub fn regenerate_vitals(&self, players: &Players, hp: bool, mp: bool) {
        let mut online = players.lock();
        let aggroed_players: HashSet<i32> = self
            .npcs
            .values()
            .filter(|npc| npc.alive)
            .filter_map(|npc| npc.aggro_target)
            .collect();
        for player in online.players.values_mut() {
            if player.hp <= 0 {
                continue;
            }
            let gid = player.game_id();
            if hp && player.hp < player.max_hp && !aggroed_players.contains(&player.id) {
                let gain = ((player.max_hp as f64) * constant("hp_recovery_rate"))
                    .round_ties_even()
                    .max(1.0) as i64;
                let before = player.hp;
                player.hp = (player.hp + gain).min(player.max_hp);
                if let Ok(frame) = (S_CREATURE_CHANGE_HP {
                    CurHp: player.hp,
                    MaxHp: player.max_hp,
                    Diff: player.hp - before,
                    Type: 1,
                    Target: gid,
                    Source: gid,
                    ..Default::default()
                })
                .encode()
                {
                    let _ = player.mailbox.try_send(frame);
                }
            }
            if mp {
                let before = player.mp;
                player.mp = player.mana.heartbeat(player.class, before, player.max_mp);
                if before == player.mp {
                    continue;
                }
                if let Ok(frame) = (S_PLAYER_CHANGE_MP {
                    Current: player.mp,
                    Max: player.max_mp,
                    Diff: player.mp - before,
                    Type: 1,
                    Target: gid,
                    Source: gid,
                })
                .encode()
                {
                    let _ = player.mailbox.try_send(frame);
                }
            }
        }
    }

    pub fn tick(
        &mut self,
        players: &Players,
        fallback_usage: &Usage,
        timing: Option<&crate::timing::Trace>,
    ) {
        let _tick = tera_profile::scope!("npc.tick");
        let now = Instant::now();
        let lock = tera_profile::scope!("npc.tick.lock_players");
        let mut online = players.lock();
        lock.stop();

        // 1. Expire old loot drops.
        let drops = tera_profile::scope!("npc.tick.drops");
        let expired_drops: Vec<(u64, WorldSpace)> = self
            .drops
            .iter()
            .filter(|(_, drop)| now >= drop.expires_at)
            .map(|(&id, drop)| (id, drop.space))
            .collect();
        for (drop_id, space) in expired_drops {
            self.drops.remove(&drop_id);
            if let Ok(frame) = (S_DESPAWN_DROPITEM { GameId: drop_id }).encode() {
                broadcast_space(&online, space, &frame);
            }
        }

        drops.stop();

        // Player positions cannot change while the tick holds the player lock.
        let index = tera_profile::scope!("npc.tick.index_players");
        let mut by_zone: HashMap<i32, Vec<(i32, [f32; 3])>> = HashMap::new();
        for player in online.players.values() {
            by_zone
                .entry(player.zone)
                .or_default()
                .push((player.id, [player.x, player.y, player.z]));
        }
        index.stop();

        let npc_index = self.snapshot(|zone| by_zone.contains_key(&zone));

        // 2. Update NPCs (respawns, perception, chase, leash, retaliation attacks).
        let _npcs = tera_profile::scope!("npc.tick.npcs");
        let Self {
            npcs,
            next_action_id,
            next_hit_id,
            impact_deadlines,
            npc_hits,
            ..
        } = self;
        for npc in npcs.values_mut() {
            if !npc.alive {
                let _respawn = tera_profile::scope!("npc.tick.npcs.respawn");
                if npc.respawn_at.is_some_and(|at| now >= at) {
                    npc.alive = true;
                    npc.hp = npc.max_hp;
                    npc.xyz = npc.spawn_xyz;
                    npc.heading = npc.spawn_heading;
                    npc.alert_target = None;
                    npc.aggro_target = None;
                    npc.active_attack = None;
                    npc.air_reaction_until = None;
                    npc.next_attack_at = None;
                    npc.combat_ai.reset();
                    npc.respawn_at = None;
                    npc.patrol_index = 0;
                    npc.next_patrol_at = None;
                    npc.abnormalities.clear();
                    npc.hp_events_fired.clear();
                    npc.npc_target = None;
                    npc.last_player_attacker = None;
                    if let Ok(frame) = npc.spawn_packet().encode() {
                        for player in online.players.values() {
                            if npc.space.contains_player(player.id, player.zone)
                                && player.visible_npcs.contains(&npc.game_id)
                            {
                                let _ = player.mailbox.try_send(frame.clone());
                            }
                        }
                    }
                }
                continue;
            }
            if let Some(until) = npc.air_reaction_until {
                if now >= until {
                    npc.air_reaction_until = None;
                    if let Ok(frame) = (S_AIR_REACTION_END {
                        Target: npc.game_id,
                        X: npc.xyz[0],
                        Y: npc.xyz[1],
                        Z: npc.xyz[2],
                    })
                    .encode()
                    {
                        npc.broadcast(&online, &frame);
                    }
                } else {
                    continue;
                }
            }
            if !npc.abnormalities.is_empty() {
                npc.expire_abnormalities(&online, now);
            }
            if npc.returning
                && npc.aggro_target.is_none()
                && npc.npc_target.is_none()
                && npc.active_attack.is_none()
            {
                npc.step_home(&online);
                continue;
            }
            if npc.alert_target.is_none()
                && npc.aggro_target.is_none()
                && npc.npc_target.is_none()
                && npc.active_attack.is_none()
            {
                let _patrol = tera_profile::scope!("npc.tick.npcs.patrol");
                npc.idle(&online, now);
            }

            npc.perceive(&online, &by_zone, now);
            if npc.npc_target.is_none()
                && !npc.returning
                && npc.active_attack.is_none()
                && npc.is_ally_fighter()
            {
                npc.npc_target = npc.find_npc_target(&npc_index);
            }

            if npc.advance_attack(
                &mut online,
                now,
                impact_deadlines.is_some(),
                next_hit_id,
                (&npc_index, npc_hits),
                timing,
            ) {
                continue;
            }

            let leash_sq = npc.template.behavior.leash_range.max(300.0).powi(2);
            let Some(target_id) = npc.aggro_target else {
                // No player to fight: an NPC opponent, if any.
                let Some(other) = npc.npc_target else {
                    npc.combat_ai.reset();
                    continue;
                };
                let within_leash = dist_sq_3d(npc.spawn_xyz, npc.xyz) <= leash_sq;
                let Some(target_xyz) = npc_index
                    .get(&other)
                    .filter(|target| target.space == npc.space && within_leash)
                    .map(|target| target.xyz)
                else {
                    npc.npc_target = None;
                    npc.next_attack_at = None;
                    npc.combat_ai.reset();
                    if dist_sq_3d(npc.xyz, npc.spawn_xyz) > 4.0 {
                        npc.returning = true;
                        npc.broadcast_status(&online, NpcStatus::Return, 0);
                    }
                    continue;
                };
                npc.engage(
                    &online,
                    now,
                    (0, Some(other), target_xyz),
                    (next_action_id, impact_deadlines),
                    fallback_usage,
                );
                continue;
            };
            let _engage = tera_profile::scope!("npc.tick.npcs.engage");
            let target_pos = online
                .players
                .get(&target_id)
                .filter(|p| {
                    npc.space.contains_player(p.id, p.zone)
                        && p.hp > 0
                        && p.visible_npcs.contains(&npc.game_id)
                })
                .map(|p| [p.x, p.y, p.z]);
            // Like the historical `returnDistance`, the leash limits how far the NPC itself
            // strays from its spawn; measuring the target instead made an NPC at home drop a
            // player standing at the edge of its view radius in the same tick it engaged.
            let within_leash = dist_sq_3d(npc.spawn_xyz, npc.xyz) <= leash_sq;
            let Some(target_xyz) = target_pos.filter(|_| within_leash) else {
                // Lost target or exceeded leash: clear aggro and return to spawn.
                npc.aggro_target = None;
                npc.active_attack = None;
                npc.next_attack_at = None;
                npc.combat_ai.reset();
                if let Some(old) = online.players.get(&target_id)
                    && let Ok(frame) = (S_NPC_TARGET_USER {
                        Target: npc.game_id,
                        Status: 0,
                    })
                    .encode()
                {
                    let _ = old.mailbox.try_send(frame);
                }
                if dist_sq_3d(npc.xyz, npc.spawn_xyz) > 4.0 {
                    npc.returning = true;
                    npc.broadcast_status(&online, NpcStatus::Return, 0);
                }
                continue;
            };

            npc.engage(
                &online,
                now,
                (target_id, None, target_xyz),
                (next_action_id, impact_deadlines),
                fallback_usage,
            );
        }

        // 3. Scripted zone events started by AI works, health thresholds and flags.
        let groups: Vec<(WorldSpace, u32)> = npcs
            .values_mut()
            .filter_map(|npc| {
                let group = npc.combat_ai.pending_event.take()?;
                Some((npc.space, group))
            })
            .collect();
        self.apply_npc_hits(&online, now);
        for (space, group) in groups {
            self.queue_group(space, group);
        }
        self.run_events(&mut online, now);
    }
}

pub fn broadcast_space(online: &Online, space: WorldSpace, frame: &[u8]) {
    for player in online.players.values() {
        if space.contains_player(player.id, player.zone) {
            let _ = player.mailbox.try_send(frame.to_vec());
        }
    }
}

pub fn broadcast_npc_viewers(
    online: &Online,
    space: WorldSpace,
    npc_id: u64,
    exclude_char: Option<i32>,
    frame: &[u8],
) {
    for player in online.players.values().filter(|player| {
        Some(player.id) != exclude_char
            && space.contains_player(player.id, player.zone)
            && player.visible_npcs.contains(&npc_id)
    }) {
        let _ = player.mailbox.try_send(frame.to_vec());
    }
}

pub fn broadcast_space_except(online: &Online, space: WorldSpace, exclude_char: i32, frame: &[u8]) {
    for player in online.players.values() {
        if player.id != exclude_char && space.contains_player(player.id, player.zone) {
            let _ = player.mailbox.try_send(frame.to_vec());
        }
    }
}

pub(crate) fn dist_sq_2d(a: [f32; 3], b: [f32; 3]) -> f32 {
    let dx = a[0] - b[0];
    let dy = a[1] - b[1];
    dx * dx + dy * dy
}

fn dist_sq_3d(a: [f32; 3], b: [f32; 3]) -> f32 {
    let dx = a[0] - b[0];
    let dy = a[1] - b[1];
    let dz = a[2] - b[2];
    dx * dx + dy * dy + dz * dz
}

fn heading_toward(from: [f32; 3], to: [f32; 3]) -> i16 {
    let angle = (to[1] - from[1]).atan2(to[0] - from[0]);
    ((angle * (32_768.0 / PI)).round_ties_even() as i32) as i16
}

pub fn npc_key_exp(template: &NpcTemplate) -> i64 {
    if template.exp > 0 {
        template.exp
    } else {
        i64::from(template.level.max(1)) * 35
    }
}

pub fn npc_quest_key(template: &NpcTemplate) -> QuestNpc {
    template.key
}

#[cfg(test)]
mod tick_bench;

/// Rolls the historical monster loot: each bag drops on its own chance (basis points) and then
/// yields one item picked by weight, with an amount uniform in its range.
pub(crate) fn roll_loot_bags(
    bags: &[NpcLootBag],
    mut rand: impl FnMut() -> u64,
) -> Vec<(u32, i32)> {
    let mut drops = Vec::new();
    for bag in bags {
        if bag.items.is_empty() || (rand() % 10_000) as u32 >= bag.chance_bp {
            continue;
        }
        let total: u64 = bag
            .items
            .iter()
            .map(|item| u64::from(item.weight_bp.max(1)))
            .sum();
        let mut pick = rand() % total;
        let Some(item) = bag.items.iter().find(|item| {
            let weight = u64::from(item.weight_bp.max(1));
            if pick < weight {
                return true;
            }
            pick -= weight;
            false
        }) else {
            continue;
        };
        if item.item_id == 0 || item.min_amount <= 0 || item.max_amount < item.min_amount {
            continue;
        }
        let span = (item.max_amount - item.min_amount + 1) as u64;
        drops.push((item.item_id, item.min_amount + (rand() % span) as i32));
    }
    drops
}

#[cfg(test)]
mod tests {
    use super::*;

    fn bag(chance_bp: u32, items: &[(u32, i32, i32, u32)]) -> NpcLootBag {
        NpcLootBag {
            chance_bp,
            items: items
                .iter()
                .map(
                    |&(item_id, min_amount, max_amount, weight_bp)| tera_datacenter::NpcLootItem {
                        item_id,
                        min_amount,
                        max_amount,
                        weight_bp,
                    },
                )
                .collect(),
        }
    }

    #[test]
    fn loot_bags_roll_chance_weight_and_amount() {
        let bags = [
            bag(500, &[(GOLD_ITEM_ID, 100, 110, 10_000)]),
            bag(10_000, &[(8001, 1, 1, 3_000), (6551, 2, 4, 7_000)]),
            bag(0, &[(99, 1, 1, 10_000)]),
        ];
        // Gold: chance roll 499 < 500 drops, amount 100 + 7 % 11. Bag 2: weight 3_000 picks the
        // second item, amount 2 + 5 % 3. The zero-chance bag never drops.
        let mut rolls = [499, 0, 7, 9_999, 3_000, 5, 0].into_iter();
        let drops = roll_loot_bags(&bags, || rolls.next().unwrap());
        assert_eq!(drops, [(GOLD_ITEM_ID, 107), (6551, 4)]);

        // A failed chance roll consumes no further numbers and drops nothing.
        let mut rolls = [500, 10_000, 2_999, 0, 0].into_iter();
        let drops = roll_loot_bags(&bags, || rolls.next().unwrap());
        assert_eq!(drops, [(8001, 1)]);
    }

    #[test]
    fn historical_loot_tables_resolve_every_bag() {
        let world = tera_datacenter::world_tables::embedded().unwrap();
        let lists: HashSet<u64> = world["lootBags"]
            .as_array()
            .unwrap()
            .iter()
            .map(|bag| bag["id"].as_u64().unwrap())
            .collect();
        let rows = world["npcLoot"].as_array().unwrap();
        assert!(!rows.is_empty());
        for row in rows {
            for bag in row["bags"].as_array().unwrap() {
                assert!(lists.contains(&bag["bag"].as_u64().unwrap()), "{row}");
                assert!((1..=10_000).contains(&bag["chanceBp"].as_u64().unwrap()));
            }
        }
    }
    use crate::online::Player;
    use tokio::sync::mpsc;

    #[test]
    fn objective_markers_appear_once_their_appear_task_is_complete() {
        let directory = tempfile::tempdir().unwrap();
        let root = directory.path();
        std::fs::write(
            root.join("npcs.tsv"),
            "header
9	205	730250	1	100	1	0	Marker
9	206	31	1	100	1	0	Guide
",
        )
        .unwrap();
        std::fs::write(
            root.join("spawns.tsv"),
            "header
5	9	205	0	0	0
5	9	206	10	0	0
",
        )
        .unwrap();
        let overlay = root.join("content.json");
        std::fs::write(
            &overlay,
            r#"{"npcPhases":[
                {"npc":{"huntingZoneId":9,"templateId":205},"shapeId":730250,
                 "appear":{"questId":700,"taskId":1},"hide":{"questId":700,"taskId":2},
                 "hideAfterTask":true,"appearAfterTask":true},
                {"npc":{"huntingZoneId":9,"templateId":206},"shapeId":31,
                 "appear":{"questId":700,"taskId":1},"hide":{"questId":700,"taskId":2}}
            ]}"#,
        )
        .unwrap();
        let mut catalog = RuntimeCatalog::from_cache(root).unwrap();
        catalog.load_world_content(&overlay).unwrap();
        let visible_at = |step| {
            let quest = tera_database::SavedQuest {
                id: 700,
                step,
                progress: 0,
                target_count: 1,
                completed: false,
                terminal_task: None,
            };
            let mut registry = NpcRegistry::default();
            let mut visible = HashSet::new();
            let result = registry.spawn_near(
                WorldSpace::Shared(5),
                &catalog,
                [0.0; 3],
                &mut visible,
                &HashMap::from([(700, &quest)]),
            );
            let mut templates: Vec<_> = result
                .spawned
                .iter()
                .map(|spawn| spawn.npc.template_id)
                .collect();
            templates.sort_unstable();
            templates
        };
        // The marker floats over task 2's target only; the plain phase keeps task 1.
        assert_eq!(visible_at(1), [206]);
        assert_eq!(visible_at(2), [205]);
        assert_eq!(visible_at(3), Vec::<u32>::new());
    }

    #[test]
    fn encounter_spawns_wait_for_the_stage_and_delay_and_are_isolated() {
        let directory = tempfile::tempdir().unwrap();
        let root = directory.path();
        std::fs::write(
            root.join("quests.json"),
            r#"[{"QuestId":700,"IsMission":true,"Tasks":[{"Id":1,"Kind":1},{"Id":2,"Kind":2},{"Id":3,"Kind":1}]}]"#,
        )
        .unwrap();
        std::fs::write(
            root.join("npcs.tsv"),
            "header\n9\t501\t0\t1\t100\t1\t0\tBoss\n",
        )
        .unwrap();
        std::fs::write(root.join("spawns.tsv"), "header\n5\t9\t501\t0\t0\t0\n").unwrap();
        let overlay = root.join("content.json");
        std::fs::write(
            &overlay,
            r#"{"instanceQuests":[{"questId":700,"stages":[{"taskId":2,"encounterSpawns":[
                {"npc":{"huntingZoneId":9,"templateId":501},
                 "position":{"zoneId":5,"x":1,"y":0,"z":0},"delayMs":30000,"boss":true}
            ]}]}]}"#,
        )
        .unwrap();
        let mut catalog = RuntimeCatalog::from_cache(root).unwrap();
        catalog.load_world_content(&overlay).unwrap();
        assert_eq!(catalog.encounter_zones().collect::<Vec<_>>(), [5]);
        let mut registry = NpcRegistry::default();
        let owner = WorldSpace::Solo(5, 1);
        let other = WorldSpace::Solo(5, 2);
        let mut visible = HashSet::new();
        let quest = |step| tera_database::SavedQuest {
            id: 700,
            step,
            progress: 0,
            target_count: 1,
            completed: false,
            terminal_task: None,
        };
        let result = registry.spawn_near(
            owner,
            &catalog,
            [0.0; 3],
            &mut visible,
            &HashMap::from([(700, &quest(1))]),
        );
        assert!(result.spawned.is_empty() && result.next_encounter_spawn.is_none());
        let result = registry.spawn_near(
            owner,
            &catalog,
            [0.0; 3],
            &mut visible,
            &HashMap::from([(700, &quest(2))]),
        );
        assert!(result.spawned.is_empty() && result.next_encounter_spawn.is_some());
        let result = registry.spawn_near(
            other,
            &catalog,
            [0.0; 3],
            &mut HashSet::new(),
            &HashMap::from([(700, &quest(1))]),
        );
        assert!(result.spawned.is_empty() && result.next_encounter_spawn.is_none());
        let npc = registry.npcs.values_mut().next().unwrap();
        assert!(npc.template.is_boss);
        npc.encounter.as_mut().unwrap().1 = tokio::time::Instant::now();
        let result = registry.spawn_near(
            owner,
            &catalog,
            [0.0; 3],
            &mut visible,
            &HashMap::from([(700, &quest(2))]),
        );
        assert_eq!(result.spawned.len(), 1);
        assert!(result.next_encounter_spawn.is_none());
        let game_id = result.spawned[0].game_id;
        let result = registry.spawn_near(
            owner,
            &catalog,
            [0.0; 3],
            &mut visible,
            &HashMap::from([(700, &quest(3))]),
        );
        assert_eq!(result.despawned, [(game_id, [1.0, 0.0, 0.0])]);
        assert!(registry.npcs.is_empty());
    }

    #[test]
    fn attack_selection_uses_the_most_specific_health_phase_and_available_range() {
        let directory = tempfile::tempdir().unwrap();
        let rules = directory.path().join("rules.json");
        std::fs::write(
            &rules,
            r#"{"Npcs":[{
            "Npc":{"HuntingZoneId":9,"TemplateId":501},"MaxHp":1000,
            "Behavior":{"AttackPriority":[1102],"AttackPhases":[
                {"HealthPercentAtMost":50,"AttackPriority":[1103]},
                {"HealthPercentAtMost":25,"AttackPriority":[1104]}
            ]},
            "Spawns":[{"ZoneId":5,"X":0,"Y":0,"Z":0}]
        }]}"#,
        )
        .unwrap();
        std::fs::write(
            directory.path().join("npc_skills.json"),
            r#"[{
            "HuntingZoneId":9,"TemplateId":501,"Skills":[
                {"SkillId":1101,"AttackRange":150},{"SkillId":1102,"AttackRange":100},
                {"SkillId":1103,"AttackRange":50},{"SkillId":1104,"AttackRange":40}
            ]
        }]"#,
        )
        .unwrap();
        let mut catalog = RuntimeCatalog::from_cache(directory.path()).unwrap();
        catalog.load_gameplay_rules(&rules).unwrap();
        let mut registry = NpcRegistry::default();
        registry.ensure_space(WorldSpace::Shared(5), &catalog);
        let npc = registry.npcs.values_mut().next().unwrap();
        assert_eq!(npc.select_attack(20.0, 150.0).unwrap().skill_id, 1102);
        npc.hp = 500;
        assert_eq!(npc.select_attack(20.0, 150.0).unwrap().skill_id, 1103);
        assert_eq!(npc.select_attack(75.0, 150.0).unwrap().skill_id, 1102);
        npc.hp = 250;
        assert_eq!(npc.select_attack(20.0, 150.0).unwrap().skill_id, 1104);
    }

    #[test]
    fn authored_attack_checks_range_time_and_work_cooldown() {
        use super::combat_ai::Chosen;
        use tera_datacenter::{NpcAiAction, NpcAiAttack, NpcAiCondition, NpcCombatAi};
        let directory = tempfile::tempdir().unwrap();
        let rules = directory.path().join("rules.json");
        std::fs::write(
            &rules,
            r#"{"Npcs":[{"Npc":{"HuntingZoneId":9,"TemplateId":501},
                "Spawns":[{"ZoneId":5,"X":0,"Y":0,"Z":0}]}]}"#,
        )
        .unwrap();
        let mut catalog = RuntimeCatalog::default();
        catalog.load_gameplay_rules(&rules).unwrap();
        let mut registry = NpcRegistry::default();
        registry.ensure_space(WorldSpace::Shared(5), &catalog);
        let npc = registry.npcs.values_mut().next().unwrap();
        npc.template.behavior.combat_ai = Some(NpcCombatAi {
            attacks: vec![NpcAiAttack {
                id: 8,
                action: NpcAiAction::Flee(350.0),
                probability: 1.0,
                distance_rate: 0.5,
                cooldown_ms: 10_000,
                conditions: vec![NpcAiCondition::CombatTimeBelow(15_000)],
                next: None,
            }],
            flee: None,
            triggers: Vec::new(),
        });
        let now = Instant::now();
        npc.combat_ai.started = Some(now);
        assert!(matches!(npc.choose_work(80.0, now), Chosen::Wait));
        assert!(matches!(
            npc.choose_work(20.0, now),
            Chosen::Act(NpcAiAction::Flee(350.0))
        ));
        assert!(matches!(npc.choose_work(20.0, now), Chosen::Wait));
        assert!(matches!(
            npc.choose_work(20.0, now + Duration::from_secs(10)),
            Chosen::Act(NpcAiAction::Flee(350.0))
        ));
        npc.combat_ai.reset();
        npc.combat_ai.started = Some(now);
        assert!(matches!(
            npc.choose_work(20.0, now + Duration::from_secs(15)),
            Chosen::Wait
        ));
    }

    #[test]
    fn queued_impacts_revalidate_action_and_scope_and_only_apply_once() {
        let directory = tempfile::tempdir().unwrap();
        let rules = directory.path().join("rules.json");
        std::fs::write(
            &rules,
            r#"{"Npcs":[{
                "Npc":{"HuntingZoneId":9,"TemplateId":501},
                "Spawns":[{"ZoneId":5,"X":0,"Y":0,"Z":0}]
            }]}"#,
        )
        .unwrap();
        let mut catalog = RuntimeCatalog::default();
        catalog.load_gameplay_rules(&rules).unwrap();
        let mut registry = NpcRegistry::default();
        registry.enable_impact_deadlines();
        for owner in 1..=3 {
            registry.ensure_space(WorldSpace::Solo(5, owner), &catalog);
        }
        let (mailbox, mut inbox) = mpsc::channel(16);
        let (work_mailbox, _work_inbox) = mpsc::channel(16);
        let players = Players::default();
        players.lock().players.insert(
            1,
            Player {
                id: 1,
                name: String::new(),
                zone: 5,
                level: 1,
                x: 0.0,
                y: 0.0,
                z: 0.0,
                class: 0,
                race: 0,
                gender: 0,
                hp: 100,
                mp: 100,
                max_hp: 100,
                max_mp: 100,
                mana: Default::default(),
                incoming_stats: Default::default(),
                abnormalities: Default::default(),
                mailbox,
                work_mailbox,
                avatar: Arc::new(S_SPAWN_USER::default()),
                heading: 0,
                displayed: Default::default(),
                companion: None,
                displayed_companions: Default::default(),
                pending_despawns: Vec::new(),
                visible_npcs: registry.npcs.keys().copied().collect(),
                shields: Default::default(),
                damage_guard: Default::default(),
                skill_hit_invincibility: None,
                block: Default::default(),
            },
        );
        let now = Instant::now();
        let first = now - Duration::from_millis(100);
        let protected = first - Duration::from_millis(100);
        let future = now + Duration::from_secs(30);
        let queue = registry.impact_deadlines.as_mut().unwrap();
        for npc in registry.npcs.values_mut() {
            let cancelled = npc.space == WorldSpace::Solo(5, 3);
            let mut impacts = vec![NpcImpact {
                at: if cancelled { future } else { now },
                damage: 15,
                power: 0.0,
                areas: Vec::new(),
            }];
            if !cancelled {
                impacts.push(NpcImpact {
                    at: first,
                    damage: 10,
                    power: 0.0,
                    areas: Vec::new(),
                });
                impacts.push(NpcImpact {
                    at: protected,
                    damage: 50,
                    power: 0.0,
                    areas: Vec::new(),
                });
            }
            npc.active_attack = Some(ActiveNpcAttack {
                target_npc: None,
                categories: Vec::new(),
                ignore_defence: false,
                target_id: 1,
                skill_id: 1101,
                action_id: if cancelled { 2 } else { 1 },
                hit_range: 100.0,
                attacker: crate::damage::Attacker::npc(0, 0, 1, 0.0),
                impacts,
                ends_at: future,
                end_xyz: npc.xyz,
                start_xyz: npc.xyz,
                heading: 0,
                motion: vec![(now, 0.0)],
                later_stages: Vec::new(),
                target_xyz: npc.xyz,
            });
            let scheduled = Reverse(ImpactDeadline {
                npc_id: npc.game_id,
                action_id: 1,
                at: protected,
            });
            queue.push(scheduled);
            queue.push(scheduled);
            if cancelled {
                queue.push(Reverse(ImpactDeadline {
                    npc_id: npc.game_id,
                    action_id: 2,
                    at: future,
                }));
            }
        }
        players
            .lock()
            .players
            .get_mut(&1)
            .unwrap()
            .skill_hit_invincibility = Some(crate::online::SkillHitWindow {
            time: protected..first,
            exception_categories: vec![9999],
        });
        assert_eq!(registry.next_impact_deadline(), Some(protected));
        registry.dispatch_impacts(&players, None);
        registry.dispatch_impacts(&players, None);
        assert_eq!(registry.next_impact_deadline(), Some(future));
        assert_eq!(players.lock().players[&1].hp, 75);
        let hit = inbox.try_recv().unwrap();
        assert_eq!(S_EACH_SKILL_RESULT::decode(&hit).unwrap().Value, 10);
        let hp = inbox.try_recv().unwrap();
        assert_eq!(S_CREATURE_CHANGE_HP::decode(&hp).unwrap().CurHp, 90);
        let hit = inbox.try_recv().unwrap();
        assert_eq!(S_EACH_SKILL_RESULT::decode(&hit).unwrap().Value, 15);
        let hp = inbox.try_recv().unwrap();
        assert_eq!(S_CREATURE_CHANGE_HP::decode(&hp).unwrap().CurHp, 75);
        assert!(inbox.try_recv().is_err());
    }
}
