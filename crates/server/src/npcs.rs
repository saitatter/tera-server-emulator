// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    cmp::Reverse,
    collections::{BinaryHeap, HashMap, HashSet},
    f32::consts::PI,
    io,
    sync::{
        Arc, Mutex,
        atomic::{AtomicU64, Ordering},
    },
    time::{Duration, Instant},
};

use tera_assets::constant;
use tera_database::SavedQuest;
use tera_datacenter::{
    NpcAttackSkill, NpcSpawn, NpcTemplate, QuestNpc, RuntimeCatalog, SkillArea, WorkNpcSpawn,
};
use tera_protocol::{packets::*, wire::Packet};

use crate::{
    fallbacks::{Fallback, NpcReason, Usage},
    online::{Online, Player, Players, game_id},
};

pub const GOLD_ITEM_ID: u32 = 20_000_000;
const HEALTH_POTION_ID: u32 = 6550;
/// Minor Replenishment Potable (`MpDiff`); 6550–6552 are HP potions.
const MANA_POTION_ID: u32 = 6560;
/// Area-of-interest cell edge. The historical server shares objects across the 3×3 block of
/// cells around a player, or 5×5 for `isWideBroadcaster` templates, so one cell is the distance
/// at which an NPC is always visible.
const AOI_CELL: f32 = 2_048.0;
/// Extra distance before a visible NPC is removed again, so walking along a boundary does not
/// spawn and despawn the same NPC repeatedly.
const AOI_DESPAWN_MARGIN: f32 = 512.0;

/// Squared spawn and despawn distances for a template.
fn aoi_ranges_sq(template: &NpcTemplate) -> (f32, f32) {
    let cells = if template.wide_broadcaster { 2.0 } else { 1.0 };
    let spawn = AOI_CELL * cells;
    let despawn = spawn + AOI_DESPAWN_MARGIN;
    (spawn * spawn, despawn * despawn)
}
const NPC_STATUS_COMBAT: i32 = 2;
/// NPC templates that never acquire a target by perception, so a desktop session can observe
/// them idle. Seeded from `TERA_DEBUG_PASSIVE_NPCS` (`zone:template,...`) and toggled with the
/// `!passive zone:template` chat command.
fn passive_set() -> &'static Mutex<HashSet<(u16, u32)>> {
    static PASSIVE: std::sync::OnceLock<Mutex<HashSet<(u16, u32)>>> = std::sync::OnceLock::new();
    PASSIVE.get_or_init(|| {
        Mutex::new(
            std::env::var("TERA_DEBUG_PASSIVE_NPCS")
                .unwrap_or_default()
                .split(',')
                .filter_map(parse_npc_key)
                .collect(),
        )
    })
}

fn parse_npc_key(entry: &str) -> Option<(u16, u32)> {
    let (zone, template) = entry.trim().split_once(':')?;
    Some((zone.parse().ok()?, template.parse().ok()?))
}

fn debug_passive(key: QuestNpc) -> bool {
    passive_set()
        .lock()
        .unwrap()
        .contains(&(key.hunting_zone_id, key.template_id))
}

/// Toggles a `zone:template` entry; returns whether it is now passive.
pub fn toggle_debug_passive(entry: &str) -> Option<bool> {
    let key = parse_npc_key(entry)?;
    let mut set = passive_set().lock().unwrap();
    Some(if set.remove(&key) {
        false
    } else {
        set.insert(key)
    })
}

/// Time a newly visible NPC waits before it perceives players.
const NPC_SPAWN_GRACE: Duration = Duration::from_millis(1_500);
const NPC_STATUS_PEACE: i32 = 0;
const NPC_STATUS_RETURN: i32 = 3;

/// Gap left between an NPC and its target when root motion is shortened to reach it.
const ROOT_MOTION_STOP_SHORT: f32 = 40.0;
const NPC_RUN_SPEED: i16 = 160;
/// `S_NPC_LOCATION` movement types used by the historical server: every walk, chase or
/// return step is 0 and a stop or turn in place is 7. Type 2 is never sent for NPCs.
const NPC_MOVE_WALK: i32 = 0;
const NPC_MOVE_STOP: i32 = 7;
const NPC_STEP_UNITS: f32 = 36.0;
/// Distance covered per tick while returning home (faster than a chase step).
const NPC_RETURN_STEP_UNITS: f32 = 72.0;
const NPC_PATROL_SPEED: i16 = 60;
const NPC_PATROL_STEP: f32 = 12.0;
const NPC_PATROL_PAUSE: Duration = Duration::from_secs(5);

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

    fn contains_player(self, player_id: i32, player_zone: i32) -> bool {
        match self {
            Self::Shared(zone) => player_zone == zone,
            Self::Solo(zone, owner) => player_zone == zone && player_id == owner,
        }
    }
}

#[derive(Clone)]
pub struct ActiveNpcAttack {
    pub target_id: i32,
    pub skill_id: u64,
    pub action_id: u32,
    pub hit_range: f32,
    /// Estimate used when the attack has no authored power.
    pub damage: i64,
    /// `totalAtk × Effect@atk` of the strongest impact.
    pub power: f64,
    /// NPC `Stat@atk` and level.
    pub attacker: crate::damage::Attacker,
    pub hit_at: Instant,
    pub hit_applied: bool,
    pub ends_at: Instant,
    /// Position after the skill's root motion (`AnimationData`), applied when the action ends.
    pub end_xyz: [f32; 3],
    /// Authored areas of the first impact; empty uses `hit_range` around the NPC.
    pub areas: Vec<SkillArea>,
    pub start_xyz: [f32; 3],
    pub heading: i16,
    /// Stage boundaries and the root-motion distance covered at each, starting at (start, 0).
    pub motion: Vec<(Instant, f32)>,
    /// Stages after the first, as (stage index, start time, animation), latest first.
    pub later_stages: Vec<(u32, Instant, Vec<ActionStageAnimSeq>)>,
    pub target_xyz: [f32; 3],
}

/// Wire form of authored animation sequences; empty when the stage has no root motion.
fn wire_anim_seq(seqs: &[tera_datacenter::SkillAnimSeq]) -> Vec<ActionStageAnimSeq> {
    if !seqs.iter().any(|seq| seq.distance.abs() > 0.01) {
        return Vec::new();
    }
    seqs.iter()
        .map(|seq| ActionStageAnimSeq {
            Duration: seq.duration_ms,
            XyRate: seq.xy_rate,
            ZRate: seq.z_rate,
            Distance: seq.distance,
        })
        .collect()
}

/// Unit radius added to authored areas for the target's body.
const TARGET_BODY_RADIUS: f32 = 40.0;

impl ActiveNpcAttack {
    /// NPC position at `at`: the travelled distance grows linearly within each stage
    /// (`motion` holds the stage boundaries and the distance covered by then).
    fn position_at(&self, at: Instant) -> [f32; 3] {
        let mut travelled = 0.0;
        for pair in self.motion.windows(2) {
            let ((from_at, from), (to_at, to)) = (pair[0], pair[1]);
            if at >= to_at {
                travelled = to;
                continue;
            }
            if at > from_at {
                let span = to_at.duration_since(from_at).as_secs_f32();
                let part = at.duration_since(from_at).as_secs_f32() / span.max(0.001);
                travelled = from + (to - from) * part;
            }
            break;
        }
        let rad = f32::from(self.heading) * (PI / 32_768.0);
        [
            self.start_xyz[0] + rad.cos() * travelled,
            self.start_xyz[1] + rad.sin() * travelled,
            self.start_xyz[2],
        ]
    }

    /// Whether `target` stands inside any authored area at the impact time.
    fn reaches(&self, target: [f32; 3]) -> bool {
        let origin = self.position_at(self.hit_at);
        if self.areas.is_empty() {
            return dist_sq_3d(origin, target) <= self.hit_range * self.hit_range;
        }
        let rad = f32::from(self.heading) * (PI / 32_768.0);
        let (fx, fy) = (rad.cos(), rad.sin());
        self.areas.iter().any(|area| {
            let center = [origin[0] + fx * area.offset, origin[1] + fy * area.offset];
            let (dx, dy) = (target[0] - center[0], target[1] - center[1]);
            let distance = (dx * dx + dy * dy).sqrt();
            if distance > area.radius + TARGET_BODY_RADIUS {
                return false;
            }
            if area.angle >= 359.0 || distance <= TARGET_BODY_RADIUS {
                return true;
            }
            let cos = (dx * fx + dy * fy) / distance;
            cos >= (area.angle.to_radians() * 0.5).cos()
        })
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
    pub next_attack_at: Option<Instant>,
    /// Number of attacks started; rotates through the skills in range.
    attacks_started: usize,
    pub respawn_at: Option<Instant>,
    work_origin: Option<(i32, [f32; 3])>,
}

impl SpawnedNpc {
    fn select_attack(&self, distance: f32, attack_range: f32) -> Option<&NpcAttackSkill> {
        let behavior = &self.template.behavior;
        let health = i128::from(self.hp) * 100;
        let max_hp = i128::from(self.max_hp);
        let phase = behavior
            .attack_phases
            .iter()
            .filter(|phase| {
                (1..=100).contains(&phase.health_percent_at_most)
                    && health <= max_hp * i128::from(phase.health_percent_at_most)
            })
            .min_by_key(|phase| phase.health_percent_at_most);
        let priority = phase
            .into_iter()
            .flat_map(|phase| &phase.attack_priority)
            .chain(&behavior.attack_priority);
        for id in priority {
            if let Some(skill) = self.attack_skills.iter().find(|skill| {
                skill.skill_id == *id
                    && (skill.attack_range <= 0.0 || distance <= skill.attack_range)
            }) {
                return Some(skill);
            }
        }
        // Without authored priorities, rotate through the skills that reach the target so the
        // NPC does not repeat the first catalog entry forever.
        let in_range: Vec<&NpcAttackSkill> = self
            .attack_skills
            .iter()
            .filter(|skill| {
                skill.attack_range <= 0.0 || distance <= skill.attack_range.max(attack_range)
            })
            .collect();
        in_range
            .get(self.attacks_started % in_range.len().max(1))
            .copied()
            .or_else(|| self.attack_skills.first())
    }

    /// One run step toward the spawn point; on arrival the NPC faces its spawn heading and
    /// returns to peace.
    fn step_home(&mut self, online: &Online) {
        let from = self.xyz;
        let remaining = dist_sq_3d(from, self.spawn_xyz).sqrt();
        let arrived = remaining <= NPC_RETURN_STEP_UNITS;
        self.xyz = if arrived {
            self.spawn_xyz
        } else {
            let ratio = NPC_RETURN_STEP_UNITS / remaining;
            std::array::from_fn(|i| from[i] + (self.spawn_xyz[i] - from[i]) * ratio)
        };
        self.heading = if arrived {
            self.spawn_heading
        } else {
            heading_toward(from, self.spawn_xyz)
        };
        if let Ok(frame) = (S_NPC_LOCATION {
            GameId: self.game_id,
            X: from[0],
            Y: from[1],
            Z: from[2],
            Heading: self.heading,
            Speed: NPC_RUN_SPEED,
            DestX: self.xyz[0],
            DestY: self.xyz[1],
            DestZ: self.xyz[2],
            MoveType: if arrived {
                NPC_MOVE_STOP
            } else {
                NPC_MOVE_WALK
            },
        })
        .encode()
        {
            broadcast_space(online, self.space, &frame);
        }
        if arrived {
            self.returning = false;
            if let Ok(frame) = (S_NPC_STATUS {
                GameId: self.game_id,
                HpLevel: i32::from(self.hp_level()),
                Status: NPC_STATUS_PEACE,
                ..Default::default()
            })
            .encode()
            {
                broadcast_space(online, self.space, &frame);
            }
        }
    }

    /// Peace-state behaviour: the historical `RandomMove` when the AI defines one, otherwise
    /// the authored patrol route.
    fn idle(&mut self, online: &Online, now: Instant) {
        if self.template.behavior.random_move.is_some() {
            self.wander(online, now);
        } else {
            self.patrol(online, now);
        }
    }

    fn wander(&mut self, online: &Online, now: Instant) {
        use crate::damage::Roll;
        let Some(spec) = self.template.behavior.random_move.clone() else {
            return;
        };
        let viewers: Vec<_> = online
            .players
            .values()
            .filter(|player| {
                self.space.contains_player(player.id, player.zone)
                    && player.visible_npcs.contains(&self.game_id)
            })
            .collect();
        if viewers.is_empty() {
            return;
        }
        if let Some(target) = self.wander_target {
            let from = self.xyz;
            let distance = dist_sq_2d(from, target).sqrt();
            if distance <= NPC_PATROL_STEP {
                self.wander_target = None;
            }
            if distance <= 0.01 {
                return;
            }
            self.xyz = if distance <= NPC_PATROL_STEP {
                target
            } else {
                let fraction = NPC_PATROL_STEP / distance;
                std::array::from_fn(|index| from[index] + (target[index] - from[index]) * fraction)
            };
            self.heading = heading_toward(from, target);
            if let Ok(frame) = (S_NPC_LOCATION {
                GameId: self.game_id,
                X: from[0],
                Y: from[1],
                Z: from[2],
                Heading: self.heading,
                Speed: NPC_PATROL_SPEED,
                DestX: self.xyz[0],
                DestY: self.xyz[1],
                DestZ: self.xyz[2],
                MoveType: NPC_MOVE_WALK,
            })
            .encode()
            {
                for viewer in &viewers {
                    let _ = viewer.mailbox.try_send(frame.clone());
                }
            }
            return;
        }
        let interval = Duration::from_millis(spec.check_interval_ms.max(500));
        let due = *self.next_patrol_at.get_or_insert(now + interval);
        if now < due {
            return;
        }
        self.next_patrol_at = Some(now + interval);
        let rng = &mut self.wander_rng;
        if rng.unit() < f64::from(spec.move_probability) {
            let span = (spec.max_distance - spec.min_distance).max(0.0);
            let step = spec.min_distance + span * rng.unit() as f32;
            let angle = rng.unit() as f32 * std::f32::consts::TAU;
            let mut target = [
                self.xyz[0] + step * angle.cos(),
                self.xyz[1] + step * angle.sin(),
                self.xyz[2],
            ];
            // Stay inside the move radius around the spawn point.
            let radius = spec.radius.max(0.0);
            let from_spawn = dist_sq_2d(target, self.spawn_xyz).sqrt();
            if from_spawn > radius && from_spawn > 0.0 {
                let scale = radius / from_spawn;
                target = [
                    self.spawn_xyz[0] + (target[0] - self.spawn_xyz[0]) * scale,
                    self.spawn_xyz[1] + (target[1] - self.spawn_xyz[1]) * scale,
                    self.xyz[2],
                ];
            }
            self.wander_target = Some(target);
        } else if !spec.socials.is_empty() && rng.unit() < f64::from(spec.social_probability) {
            let social = spec.socials[rng.between(0, spec.socials.len() as i32 - 1) as usize];
            if let Ok(frame) = (S_SOCIAL {
                Target: self.game_id,
                Animation: social,
                ..Default::default()
            })
            .encode()
            {
                for viewer in &viewers {
                    let _ = viewer.mailbox.try_send(frame.clone());
                }
            }
        }
    }

    fn patrol(&mut self, online: &Online, now: Instant) {
        let Some(&target) = self.patrol_points.get(self.patrol_index) else {
            return;
        };
        let allowed_at = *self.next_patrol_at.get_or_insert(now + NPC_PATROL_PAUSE);
        if now < allowed_at {
            return;
        }
        let mut viewers = online
            .players
            .values()
            .filter(|player| {
                self.space.contains_player(player.id, player.zone)
                    && player.visible_npcs.contains(&self.game_id)
            })
            .peekable();
        if viewers.peek().is_none() {
            return;
        }
        let from = self.xyz;
        let distance = dist_sq_3d(from, target).sqrt();
        if distance <= NPC_PATROL_STEP {
            self.patrol_index = (self.patrol_index + 1) % self.patrol_points.len();
            self.next_patrol_at = Some(now + NPC_PATROL_PAUSE);
        }
        if distance <= 0.01 {
            return;
        }
        self.xyz = if distance <= NPC_PATROL_STEP {
            target
        } else {
            let fraction = NPC_PATROL_STEP / distance;
            std::array::from_fn(|index| from[index] + (target[index] - from[index]) * fraction)
        };
        self.heading = heading_toward(from, target);
        if let Ok(frame) = (S_NPC_LOCATION {
            GameId: self.game_id,
            X: from[0],
            Y: from[1],
            Z: from[2],
            Heading: self.heading,
            Speed: NPC_PATROL_SPEED,
            DestX: self.xyz[0],
            DestY: self.xyz[1],
            DestZ: self.xyz[2],
            MoveType: NPC_MOVE_WALK,
        })
        .encode()
        {
            for viewer in viewers {
                let _ = viewer.mailbox.try_send(frame.clone());
            }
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

    pub fn spawn_packet(&self) -> S_SPAWN_NPC {
        let [x, y, z] = self.xyz;
        let attackable = self.can_be_attacked();
        S_SPAWN_NPC {
            GameId: self.game_id,
            X: x,
            Y: y,
            Z: z,
            Heading: self.heading,
            TemplateId: self.template.key.template_id,
            HuntingZoneId: self.template.key.hunting_zone_id,
            ShapeId: self.template.shape_id as i32,
            Level: self.template.level,
            MaxHp: self.max_hp,
            HpLevel: self.hp_level(),
            Relation: if attackable { 10 } else { 12 },
            Villager: !attackable,
            Aggressive: attackable && self.template.behavior.aggressive,
            Target: self.aggro_target.map_or(0, game_id),
            RunSpeed: NPC_RUN_SPEED,
            NpcName: self.template.name.clone(),
            ..Default::default()
        }
    }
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
}

pub fn is_npc_visible(template: &NpcTemplate, known: &HashMap<i32, &SavedQuest>) -> bool {
    if template.appear_quest_id > 0 {
        let Some(appear) = known.get(&template.appear_quest_id) else {
            return false;
        };
        let appeared = if template.appear_quest_task_id > 0 {
            appear.completed || appear.step == 0 || appear.step >= template.appear_quest_task_id
        } else {
            appear.completed
        };
        if !appeared {
            return false;
        }
    }
    if template.hide_quest_id > 0
        && let Some(hide) = known.get(&template.hide_quest_id)
    {
        let hidden = if template.hide_quest_task_id > 0 {
            hide.completed
                || hide.step == 0
                || hide.step > template.hide_quest_task_id
                || (template.hide_at_task_start && hide.step == template.hide_quest_task_id)
        } else {
            hide.completed
        };
        if hidden {
            return false;
        }
    }
    true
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

impl NpcRegistry {
    pub(crate) fn enable_impact_deadlines(&mut self) {
        self.impact_deadlines = Some(BinaryHeap::new());
    }

    pub(crate) fn next_impact_deadline(&mut self) -> Option<Instant> {
        let queue = self.impact_deadlines.as_mut()?;
        while let Some(&Reverse(deadline)) = queue.peek() {
            if self
                .npcs
                .get(&deadline.npc_id)
                .is_some_and(|npc| deadline.matches(npc))
            {
                return Some(deadline.at);
            }
            queue.pop();
        }
        None
    }

    pub(crate) fn dispatch_impacts(
        &mut self,
        players: &Players,
        timing: Option<&crate::timing::Trace>,
    ) {
        let Some(queue) = self.impact_deadlines.as_mut() else {
            return;
        };
        let now = Instant::now();
        let mut online = players.lock().unwrap();
        while let Some(&Reverse(deadline)) = queue.peek() {
            if deadline.at > now {
                break;
            }
            queue.pop();
            let Some(npc) = self
                .npcs
                .get_mut(&deadline.npc_id)
                .filter(|npc| deadline.matches(npc))
            else {
                continue;
            };
            if let Some(attack) = npc.active_attack.as_mut() {
                attack.hit_applied = true;
                let attack = attack.clone();
                if resolve_attack_hit(npc, &attack, &mut online, &mut self.next_hit_id, timing) {
                    npc.aggro_target = None;
                }
            }
        }
    }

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

    pub fn ensure_space(&mut self, space: WorldSpace, catalog: &RuntimeCatalog) {
        if !self.initialized_spaces.insert(space) {
            return;
        }
        for spawn in catalog.combat.spawns(space.zone_id()) {
            self.insert_spawn(space, catalog, spawn, None);
        }
    }

    fn insert_spawn(
        &mut self,
        space: WorldSpace,
        catalog: &RuntimeCatalog,
        spawn: &NpcSpawn,
        work_origin: Option<(i32, [f32; 3])>,
    ) {
        let Some(template) = catalog.combat.npc(spawn.npc).cloned() else {
            return;
        };
        let id = NEXT_WORLD_NPC_ID.fetch_add(1, Ordering::Relaxed);
        let max_hp = template.max_hp.max(1);
        let attack_skills = catalog.combat.npc_attack_skills(spawn.npc).to_vec();
        self.npcs.insert(
            id,
            SpawnedNpc {
                game_id: id,
                space,
                template,
                attack_skills,
                spawn_xyz: spawn.xyz,
                spawn_heading: spawn.heading,
                xyz: spawn.xyz,
                heading: spawn.heading,
                hp: max_hp,
                max_hp,
                alive: true,
                passive: spawn.passive,
                patrol_points: spawn.patrol_points.clone(),
                patrol_index: 0,
                next_patrol_at: None,
                wander_target: None,
                wander_rng: crate::damage::SplitMix(id),
                alert_target: None,
                returning: false,
                engage_after: None,
                aggro_target: None,
                active_attack: None,
                next_attack_at: None,
                attacks_started: 0,
                respawn_at: None,
                work_origin,
            },
        );
    }

    pub fn unit_roll(&mut self) -> f32 {
        (self.next_rand() >> 40) as f32 / 16_777_216.0
    }

    pub fn spawn_work(
        &mut self,
        space: WorldSpace,
        catalog: &RuntimeCatalog,
        work_origin: (i32, [f32; 3]),
        heading: i16,
        spawns: &[WorkNpcSpawn],
    ) -> bool {
        let mut added = false;
        let [x, y, z] = work_origin.1;
        for spawn in spawns {
            let (min, max) = (spawn.min_distance, spawn.max_distance);
            if !(1..=64).contains(&spawn.count)
                || !(0.0..=max).contains(&min)
                || !max.is_finite()
                || catalog.combat.npc(spawn.npc).is_none()
            {
                continue;
            }
            let existing = self
                .npcs
                .values()
                .filter(|npc| {
                    npc.space == space
                        && npc.alive
                        && npc.template.key == spawn.npc
                        && npc.work_origin == Some(work_origin)
                })
                .count();
            for _ in existing..spawn.count as usize {
                let position = (0..8).find_map(|_| {
                    let angle = self.unit_roll() * std::f32::consts::TAU;
                    let radius = min + self.unit_roll() * (max - min);
                    let xyz = [x + angle.cos() * radius, y + angle.sin() * radius, z];
                    xyz.iter().all(|v| v.abs() <= 1_000_000.0).then_some(xyz)
                });
                let Some(xyz) = position else { break };
                self.insert_spawn(
                    space,
                    catalog,
                    &NpcSpawn {
                        zone_id: space.zone_id(),
                        npc: spawn.npc,
                        xyz,
                        heading,
                        passive: false,
                        patrol_points: Vec::new(),
                    },
                    Some(work_origin),
                );
                added = true;
            }
        }
        added
    }

    pub fn has_work_npcs(&self, space: WorldSpace) -> bool {
        self.npcs
            .values()
            .any(|npc| npc.space == space && npc.work_origin.is_some())
    }

    pub fn spawn_near(
        &mut self,
        space: WorldSpace,
        catalog: &RuntimeCatalog,
        origin: [f32; 3],
        already_visible: &mut HashSet<u64>,
        known: &HashMap<i32, &SavedQuest>,
    ) -> (Vec<VisibleWorldNpc>, Vec<(u64, [f32; 3])>) {
        self.ensure_space(space, catalog);
        let mut spawned = Vec::new();
        let mut despawned = Vec::new();
        for npc in self.npcs.values_mut() {
            if npc.space != space || !npc.alive {
                continue;
            }
            let visible_by_phase = is_npc_visible(&npc.template, known);
            if !visible_by_phase {
                if already_visible.remove(&npc.game_id) {
                    npc.alert_target = None;
                    npc.aggro_target = None;
                    npc.active_attack = None;
                    despawned.push((npc.game_id, npc.xyz));
                }
                continue;
            }
            let d2 = dist_sq_2d(npc.xyz, origin);
            let (spawn_sq, despawn_sq) = aoi_ranges_sq(&npc.template);
            if d2 > despawn_sq {
                if already_visible.remove(&npc.game_id) {
                    despawned.push((npc.game_id, npc.xyz));
                }
                continue;
            }
            if d2 <= spawn_sq && already_visible.insert(npc.game_id) {
                if npc.aggro_target.is_none() {
                    npc.engage_after = Some(Instant::now() + NPC_SPAWN_GRACE);
                }
                if !npc.template.is_villager {
                    eprintln!(
                        "[NpcSpawn] Spawning {}:{} (gid={:#x}, shape={}) at ({:.0},{:.0},{:.0}) dist={:.0}",
                        npc.template.key.hunting_zone_id,
                        npc.template.key.template_id,
                        npc.game_id,
                        npc.template.shape_id,
                        npc.xyz[0],
                        npc.xyz[1],
                        npc.xyz[2],
                        d2.sqrt()
                    );
                }
                spawned.push(VisibleWorldNpc {
                    game_id: npc.game_id,
                    npc: npc.template.key,
                    xyz: npc.xyz,
                    is_villager: npc.template.is_villager,
                    packet: npc.spawn_packet(),
                });
            }
        }
        (spawned, despawned)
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
        explicit_target: u64,
    ) -> Vec<u64> {
        let range = if range > 0.0 { range } else { 220.0 };
        let range_sq = range * range;
        if explicit_target != 0
            && visible.contains(&explicit_target)
            && let Some(npc) = self.npcs.get(&explicit_target)
            && npc.space == space
            && npc.alive
            && npc.can_be_attacked()
            && dist_sq_3d(npc.xyz, origin) <= (range + 80.0).powi(2)
        {
            return vec![explicit_target];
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
                let dx = npc.xyz[0] - origin[0];
                let dy = npc.xyz[1] - origin[1];
                let dz = npc.xyz[2] - origin[2];
                let d2 = dx * dx + dy * dy + dz * dz;
                if d2 > range_sq {
                    return None;
                }
                if let Some(min_cos) = half_cos {
                    let horiz = (dx * dx + dy * dy).sqrt();
                    if horiz > 1.0 && (dx * fx + dy * fy) / horiz < min_cos {
                        return None;
                    }
                }
                Some((d2, npc.game_id))
            })
            .collect();
        hits.sort_by(|(a, _), (b, _)| a.total_cmp(b));
        hits.into_iter().map(|(_, id)| id).take(8).collect()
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
        let applied_damage = damage.max(1).min(npc.hp);
        npc.hp -= applied_damage;
        let killed = npc.hp == 0;
        // Ambient spawns are only non-aggressive: like any monster without
        // `isAggressiveMonster`, they fight back once attacked.
        let engages = !debug_passive(npc.template.key);
        let newly_aggroed = !killed && engages && npc.aggro_target != Some(attacker_char_id);
        if killed {
            npc.alive = false;
            npc.aggro_target = None;
            npc.active_attack = None;
            npc.next_attack_at = None;
            let respawn_ms = npc.template.behavior.respawn_ms.max(100);
            npc.respawn_at = Some(Instant::now() + Duration::from_millis(respawn_ms));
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
        };
        if killed && npc.work_origin.is_some() {
            self.npcs.remove(&npc_id);
        }
        Some(result)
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
            let gold = (template.level * 25 + 10).max(10);
            to_spawn.push((GOLD_ITEM_ID, gold, [xyz[0] + 20.0, xyz[1], xyz[2]]));
            if self.next_rand().is_multiple_of(2) {
                let potion = if self.next_rand().is_multiple_of(2) {
                    HEALTH_POTION_ID
                } else {
                    MANA_POTION_ID
                };
                to_spawn.push((potion, 1, [xyz[0] - 20.0, xyz[1] + 15.0, xyz[2]]));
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

    pub fn cleanup_solo(&mut self, char_id: i32) {
        self.initialized_spaces
            .retain(|space| !matches!(space, WorldSpace::Solo(_, owner) if *owner == char_id));
        self.npcs
            .retain(|_, npc| !matches!(npc.space, WorldSpace::Solo(_, owner) if owner == char_id));
        self.drops.retain(
            |_, drop| !matches!(drop.space, WorldSpace::Solo(_, owner) if owner == char_id),
        );
    }

    /// Out-of-combat recovery. HP follows `UserHpRecovery` (a fraction of maximum HP per
    /// interval); MP restores 4 % per call, an emulator estimate until the class `ManaPoint`
    /// rules are reconstructed.
    pub fn regenerate_vitals(&self, players: &Players, hp: bool, mp: bool) {
        let mut online = players.lock().unwrap();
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
            if mp && player.mp < player.max_mp {
                let gain = (player.max_mp / 25).max(1);
                let before = player.mp;
                player.mp = (player.mp + gain).min(player.max_mp);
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
        let mut online = players.lock().unwrap();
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

        // 2. Update NPCs (respawns, perception, chase, leash, retaliation attacks).
        let _npcs = tera_profile::scope!("npc.tick.npcs");
        let Self {
            npcs,
            next_action_id,
            next_hit_id,
            impact_deadlines,
            ..
        } = self;
        for (&npc_id, npc) in npcs.iter_mut() {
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
                    npc.next_attack_at = None;
                    npc.respawn_at = None;
                    npc.patrol_index = 0;
                    npc.next_patrol_at = None;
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
            if npc.returning && npc.aggro_target.is_none() && npc.active_attack.is_none() {
                npc.step_home(&online);
                continue;
            }
            if npc.alert_target.is_none()
                && npc.aggro_target.is_none()
                && npc.active_attack.is_none()
            {
                let _patrol = tera_profile::scope!("npc.tick.npcs.patrol");
                npc.idle(&online, now);
            }

            // Alert & aggressive perception when idle.
            let perception = tera_profile::scope!("npc.tick.npcs.perception");
            if npc.aggro_target.is_none()
                && !npc.returning
                && npc.engage_after.is_none_or(|at| now >= at)
                && !debug_passive(npc.template.key)
                // Ambient spawns never start a fight, but like the historical caution state
                // they still turn toward and watch a player inside their alert radius.
                && (npc.can_be_attacked() || npc.template.behavior.passive_caution)
            {
                let aggro_radius =
                    if !npc.passive && npc.can_be_attacked() && npc.template.behavior.aggressive {
                        npc.template.behavior.aggro_radius.max(0.0)
                    } else {
                        0.0
                    };
                let alert_radius = npc.template.behavior.alert_radius.max(0.0);
                let aggro_sq = aggro_radius * aggro_radius;
                let alert_sq = alert_radius * alert_radius;

                // The nearest perceivable player within the larger radius is also the nearest
                // within the smaller one whenever any player is inside it.
                let nearest = (aggro_sq.max(alert_sq) > 0.0)
                    .then(|| {
                        let candidates = by_zone
                            .get(&npc.space.zone_id())
                            .map_or(&[][..], Vec::as_slice);
                        nearest_perceiving(&online, candidates, npc, aggro_sq.max(alert_sq))
                    })
                    .flatten();
                if aggro_radius > 0.0
                    && let Some(spot) = nearest
                        .filter(|&(_, distance)| distance <= aggro_sq)
                        .map(|(player, _)| player)
                {
                    let heading = heading_toward(npc.xyz, [spot.x, spot.y, spot.z]);
                    npc.alert_target = None;
                    npc.aggro_target = Some(spot.id);
                    if alert_radius > 0.0 && npc.heading != heading {
                        npc.heading = heading;
                        if let Ok(loc) = (S_NPC_LOCATION {
                            GameId: npc.game_id,
                            X: npc.xyz[0],
                            Y: npc.xyz[1],
                            Z: npc.xyz[2],
                            Heading: heading,
                            Speed: 60,
                            DestX: npc.xyz[0],
                            DestY: npc.xyz[1],
                            DestZ: npc.xyz[2],
                            MoveType: NPC_MOVE_STOP,
                        })
                        .encode()
                        {
                            broadcast_space(&online, npc.space, &loc);
                        }
                    }
                    // Entering the combat state is announced for every aggressive acquisition
                    // (FSM states: 0 peace, 1 caution, 2 combat, 3 return, 4 dead).
                    if let Ok(status) = (S_NPC_STATUS {
                        GameId: npc.game_id,
                        HpLevel: i32::from(npc.hp_level()),
                        Target: spot.game_id(),
                        Status: NPC_STATUS_COMBAT,
                        ..Default::default()
                    })
                    .encode()
                    {
                        broadcast_space(&online, npc.space, &status);
                    }
                    if let Ok(frame) = (S_NPC_TARGET_USER {
                        Target: npc.game_id,
                        Status: 1,
                    })
                    .encode()
                    {
                        let _ = spot.mailbox.try_send(frame);
                    }
                } else if alert_radius > 0.0 {
                    if let Some(spot) = nearest
                        .filter(|&(_, distance)| distance <= alert_sq)
                        .map(|(player, _)| player)
                    {
                        let heading = heading_toward(npc.xyz, [spot.x, spot.y, spot.z]);
                        let heading_delta = i32::from(heading.wrapping_sub(npc.heading)).abs();
                        if npc.alert_target != Some(spot.id) || heading_delta > 512 {
                            npc.alert_target = Some(spot.id);
                            if npc.heading != heading {
                                npc.heading = heading;
                                if let Ok(loc) = (S_NPC_LOCATION {
                                    GameId: npc.game_id,
                                    X: npc.xyz[0],
                                    Y: npc.xyz[1],
                                    Z: npc.xyz[2],
                                    Heading: heading,
                                    Speed: 60,
                                    DestX: npc.xyz[0],
                                    DestY: npc.xyz[1],
                                    DestZ: npc.xyz[2],
                                    MoveType: NPC_MOVE_STOP,
                                })
                                .encode()
                                {
                                    broadcast_space(&online, npc.space, &loc);
                                }
                            }
                            if let Ok(status) = (S_NPC_STATUS {
                                GameId: npc.game_id,
                                HpLevel: i32::from(npc.hp_level()),
                                Target: spot.game_id(),
                                Status: 1,
                                ..Default::default()
                            })
                            .encode()
                            {
                                broadcast_space(&online, npc.space, &status);
                            }
                        }
                    } else if npc.alert_target.take().is_some() {
                        if npc.heading != npc.spawn_heading {
                            npc.heading = npc.spawn_heading;
                            if let Ok(loc) = (S_NPC_LOCATION {
                                GameId: npc.game_id,
                                X: npc.xyz[0],
                                Y: npc.xyz[1],
                                Z: npc.xyz[2],
                                Heading: npc.spawn_heading,
                                Speed: 60,
                                DestX: npc.xyz[0],
                                DestY: npc.xyz[1],
                                DestZ: npc.xyz[2],
                                MoveType: NPC_MOVE_STOP,
                            })
                            .encode()
                            {
                                broadcast_space(&online, npc.space, &loc);
                            }
                        }
                        if let Ok(status) = (S_NPC_STATUS {
                            GameId: npc.game_id,
                            HpLevel: i32::from(npc.hp_level()),
                            Target: 0,
                            Status: 0,
                            ..Default::default()
                        })
                        .encode()
                        {
                            broadcast_space(&online, npc.space, &status);
                        }
                    }
                }
            }

            perception.stop();

            // Resolve an in-flight NPC attack animation (delayed impact + delayed S_ACTION_END).
            if let Some(mut attack) = npc.active_attack.take() {
                let _attack = tera_profile::scope!("npc.tick.npcs.attack");
                let space = npc.space;
                let npc_gid = npc.game_id;
                let npc_xyz = npc.xyz;
                let npc_heading = npc.heading;
                let npc_template_id = npc.template.key.template_id;
                let mut target_died = false;

                while attack
                    .later_stages
                    .last()
                    .is_some_and(|(_, at, _)| *at <= now)
                {
                    let (index, _, seqs) = attack.later_stages.pop().unwrap();
                    let xyz = attack.position_at(now);
                    if let Ok(stage) = (S_ACTION_STAGE {
                        AnimSeq: seqs,
                        GameId: npc_gid,
                        X: xyz[0],
                        Y: xyz[1],
                        Z: xyz[2],
                        Heading: attack.heading,
                        TemplateId: npc_template_id,
                        SkillId: attack.skill_id,
                        Stage: index,
                        Speed: 1.0,
                        ProjectileSpeed: 1.0,
                        ActionId: attack.action_id,
                        EffectScale: 1.0,
                        DestX: attack.target_xyz[0],
                        DestY: attack.target_xyz[1],
                        DestZ: attack.target_xyz[2],
                        Target: game_id(attack.target_id),
                        ..Default::default()
                    })
                    .encode()
                    {
                        broadcast_space(&online, space, &stage);
                    }
                }

                if impact_deadlines.is_none() && !attack.hit_applied && now >= attack.hit_at {
                    attack.hit_applied = true;
                    target_died =
                        resolve_attack_hit(npc, &attack, &mut online, next_hit_id, timing);
                }

                let finished = attack.hit_applied && now >= attack.ends_at;
                if target_died {
                    npc.aggro_target = None;
                }
                let end_xyz = if finished { attack.end_xyz } else { npc_xyz };
                if finished {
                    npc.xyz = end_xyz;
                }
                let (skill_id, action_id) = (attack.skill_id, attack.action_id);
                npc.active_attack = if finished { None } else { Some(attack) };
                if finished
                    && let Ok(end) = (S_ACTION_END {
                        GameId: npc_gid,
                        X: end_xyz[0],
                        Y: end_xyz[1],
                        Z: end_xyz[2],
                        Heading: npc_heading,
                        TemplateId: npc_template_id,
                        SkillId: skill_id,
                        ActionId: action_id,
                        ..Default::default()
                    })
                    .encode()
                {
                    broadcast_space(&online, space, &end);
                }
                continue;
            }

            let Some(target_id) = npc.aggro_target else {
                continue;
            };
            let _engage = tera_profile::scope!("npc.tick.npcs.engage");
            let leash_sq = npc.template.behavior.leash_range.max(300.0).powi(2);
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
                    if let Ok(frame) = (S_NPC_STATUS {
                        GameId: npc.game_id,
                        HpLevel: i32::from(npc.hp_level()),
                        Status: NPC_STATUS_RETURN,
                        ..Default::default()
                    })
                    .encode()
                    {
                        broadcast_space(&online, npc.space, &frame);
                    }
                }
                continue;
            };

            let attack_range = npc.template.behavior.attack_range.max(60.0);
            let dist = dist_sq_3d(npc.xyz, target_xyz).sqrt();
            npc.heading = heading_toward(npc.xyz, target_xyz);
            if dist <= attack_range {
                if npc.next_attack_at.is_some_and(|at| now < at) {
                    continue;
                }
                let chosen_skill = npc.select_attack(dist, attack_range);
                let raw_skill_id = chosen_skill.map_or(1101u32, |s| s.skill_id);
                let record_fallback = |reason| {
                    fallback_usage.record(Fallback::NpcAttack {
                        hunting_zone_id: npc.template.key.hunting_zone_id,
                        template_id: npc.template.key.template_id,
                        skill_id: raw_skill_id,
                        reason,
                    })
                };
                match chosen_skill {
                    None => record_fallback(NpcReason::MissingAttackDefinition),
                    Some(skill) => {
                        if skill.hit_delay_ms == 0 || skill.fallbacks.hit_delay {
                            record_fallback(NpcReason::MissingHitDelay);
                        }
                        if skill.attack_range <= 0.0 || skill.fallbacks.range {
                            record_fallback(NpcReason::MissingAttackRange);
                        }
                    }
                }
                let duration_ms = chosen_skill
                    .map_or(1_400, |s| s.duration_ms)
                    .clamp(600, 10_000);
                let hit_delay_ms = chosen_skill
                    .map_or(500, |s| {
                        if s.hit_delay_ms > 0 {
                            s.hit_delay_ms
                        } else {
                            400
                        }
                    })
                    .clamp(150, duration_ms.saturating_sub(100).max(150));
                let skill_range =
                    chosen_skill.map_or(attack_range, |s| s.attack_range.max(attack_range));
                let hit_range = (skill_range + 90.0).max(180.0);
                let mult = chosen_skill.map_or(1.0, |s| s.damage_multiplier.clamp(0.25, 4.0));
                let cooldown = Duration::from_millis(
                    npc.template.behavior.attack_cooldown_ms.max(duration_ms),
                );
                let base_damage = if npc.template.behavior.attack_damage > 0 {
                    npc.template.behavior.attack_damage
                } else {
                    record_fallback(NpcReason::EstimatedDamage);
                    (i64::from(npc.template.level) * 18 + 25).max(15)
                };
                let damage = ((base_damage as f32) * mult).round().max(10.0) as i64;
                let power = chosen_skill.map_or(0.0, |s| {
                    s.impacts
                        .iter()
                        .map(|impact| impact.power)
                        .fold(0.0, f64::max)
                });
                let attacker = crate::damage::Attacker::npc(
                    npc.template.key.hunting_zone_id,
                    npc.template.key.template_id,
                    npc.template.level,
                    npc.template.attack,
                );
                let space = npc.space;
                let npc_gid = npc.game_id;
                let npc_xyz = npc.xyz;
                let npc_heading = npc.heading;
                let npc_template_id = npc.template.key.template_id;
                let npc_hz = u64::from(npc.template.key.hunting_zone_id);
                let skill_id = (1u64 << 32)
                    | (1u64 << 28)
                    | ((npc_hz & 0xFFF) << 16)
                    | (u64::from(raw_skill_id) & 0xFFFF);
                let target_gid = game_id(target_id);
                // Every authored stage is played in order; later stages start when the previous
                // stage's duration has elapsed (a jump's landing is its own stage).
                // Forward root motion is shortened so the NPC lands at its target instead of
                // overshooting it; the client follows the distance in each animation sequence.
                let authored_travel = chosen_skill.map_or(0.0, |s| s.root_motion_distance);
                let scale = if authored_travel > 1.0 {
                    ((dist - ROOT_MOTION_STOP_SHORT).max(0.0) / authored_travel).min(1.0)
                } else {
                    1.0
                };
                let mut stages: Vec<(Duration, Vec<ActionStageAnimSeq>)> = Vec::new();
                let mut motion = vec![(now, 0.0_f32)];
                let mut stage_offset = Duration::ZERO;
                let mut travel = 0.0_f32;
                if let Some(skill) = chosen_skill {
                    for (index, seqs) in skill.stage_anim_seqs.iter().enumerate() {
                        let scaled: Vec<tera_datacenter::SkillAnimSeq> = seqs
                            .iter()
                            .map(|seq| tera_datacenter::SkillAnimSeq {
                                distance: seq.distance * scale,
                                ..*seq
                            })
                            .collect();
                        stages.push((stage_offset, wire_anim_seq(&scaled)));
                        let stage_ms = skill.stage_durations_ms.get(index).copied().unwrap_or(0);
                        stage_offset += Duration::from_millis(stage_ms.clamp(0, 10_000) as u64);
                        travel += scaled
                            .iter()
                            .map(|seq| seq.distance * seq.xy_rate)
                            .sum::<f32>();
                        motion.push((now + stage_offset, travel));
                    }
                }
                if stages.is_empty() {
                    stages.push((Duration::ZERO, Vec::new()));
                }
                let duration_ms = duration_ms.max(stage_offset.as_millis() as u64);
                let rad = f32::from(npc.heading) * (PI / 32_768.0);
                let end_xyz = [
                    npc.xyz[0] + rad.cos() * travel,
                    npc.xyz[1] + rad.sin() * travel,
                    npc.xyz[2],
                ];
                let areas: Vec<SkillArea> = chosen_skill
                    .and_then(|s| s.impacts.first())
                    .map(|impact| impact.areas.clone())
                    .unwrap_or_default();
                npc.next_attack_at = Some(now + cooldown);
                npc.attacks_started = npc.attacks_started.wrapping_add(1);
                *next_action_id = next_action_id.wrapping_add(1).max(1);
                let action_id = *next_action_id;
                {
                    let hit_at = now + Duration::from_millis(hit_delay_ms);
                    npc.active_attack = Some(ActiveNpcAttack {
                        target_id,
                        skill_id,
                        action_id,
                        hit_range,
                        damage,
                        power,
                        attacker,
                        hit_at,
                        hit_applied: false,
                        ends_at: now + Duration::from_millis(duration_ms),
                        end_xyz,
                        areas,
                        start_xyz: npc_xyz,
                        heading: npc_heading,
                        motion,
                        later_stages: stages
                            .drain(1..)
                            .enumerate()
                            .map(|(index, (offset, seqs))| (index as u32 + 1, now + offset, seqs))
                            .rev()
                            .collect(),
                        target_xyz,
                    });
                    if let Some(queue) = impact_deadlines {
                        queue.push(Reverse(ImpactDeadline {
                            at: hit_at,
                            npc_id,
                            action_id,
                        }));
                    }
                }

                let first_seq = stages.pop().map(|(_, seqs)| seqs).unwrap_or_default();
                if let Ok(stage) = (S_ACTION_STAGE {
                    AnimSeq: first_seq,
                    GameId: npc_gid,
                    X: npc_xyz[0],
                    Y: npc_xyz[1],
                    Z: npc_xyz[2],
                    Heading: npc_heading,
                    TemplateId: npc_template_id,
                    SkillId: skill_id,
                    Speed: 1.0,
                    ProjectileSpeed: 1.0,
                    ActionId: action_id,
                    EffectScale: 1.0,
                    DestX: target_xyz[0],
                    DestY: target_xyz[1],
                    DestZ: target_xyz[2],
                    Target: target_gid,
                    ..Default::default()
                })
                .encode()
                {
                    broadcast_space(&online, space, &stage);
                }
            } else {
                // Chase step toward target.
                let step = NPC_STEP_UNITS.min((dist - attack_range * 0.85).max(1.0));
                let ratio = step / dist;
                let from = npc.xyz;
                npc.xyz = [
                    from[0] + (target_xyz[0] - from[0]) * ratio,
                    from[1] + (target_xyz[1] - from[1]) * ratio,
                    from[2] + (target_xyz[2] - from[2]) * ratio,
                ];
                if let Ok(frame) = (S_NPC_LOCATION {
                    GameId: npc.game_id,
                    X: from[0],
                    Y: from[1],
                    Z: from[2],
                    Heading: npc.heading,
                    Speed: NPC_RUN_SPEED,
                    DestX: npc.xyz[0],
                    DestY: npc.xyz[1],
                    DestZ: npc.xyz[2],
                    MoveType: NPC_MOVE_WALK,
                })
                .encode()
                {
                    broadcast_space(&online, npc.space, &frame);
                }
            }
        }
    }
}

impl ImpactDeadline {
    fn matches(self, npc: &SpawnedNpc) -> bool {
        npc.alive
            && npc.active_attack.as_ref().is_some_and(|attack| {
                !attack.hit_applied
                    && attack.hit_at == self.at
                    && attack.action_id == self.action_id
            })
    }
}

fn resolve_attack_hit(
    npc: &SpawnedNpc,
    attack: &ActiveNpcAttack,
    online: &mut Online,
    next_hit_id: &mut u32,
    timing: Option<&crate::timing::Trace>,
) -> bool {
    let space = npc.space;
    let npc_gid = npc.game_id;
    let npc_xyz = npc.xyz;
    let npc_hz_u16 = npc.template.key.hunting_zone_id;
    let npc_template_id = npc.template.key.template_id;
    let dispatch = timing.map(|_| Instant::now());
    if let Some(target) = online.players.get_mut(&attack.target_id)
        && space.contains_player(target.id, target.zone)
        && target.hp > 0
        && target.visible_npcs.contains(&npc_gid)
        && attack.reaches([target.x, target.y, target.z])
    {
        *next_hit_id = next_hit_id.wrapping_add(1).max(1);
        let hit_id = *next_hit_id;
        let target_gid = target.game_id();
        let target_xyz = [target.x, target.y, target.z];
        let before_hp = target.hp;
        let damage = if attack.power > 0.0 {
            let defender = crate::damage::Defender::player(
                target.class,
                target.level,
                target.incoming_stats.gear_defense,
                target.incoming_stats.endurance_bonus(),
            );
            let hit = crate::damage::Hit {
                power: attack.power,
                physical_factor: 1.0,
                magical_factor: 1.0,
                damage_type: tera_datacenter::DamageType::None,
                ignore_defence_rate: 0.0,
                critical_rate: 1.0,
                direction: crate::damage::Direction::from_positions(
                    target_xyz,
                    target.heading,
                    npc_xyz,
                ),
            };
            let seed = (u64::from(hit_id) << 32) ^ npc_gid ^ attack.skill_id;
            crate::damage::resolve(
                &attack.attacker,
                &defender,
                &hit,
                &mut crate::damage::SplitMix(seed),
            )
            .amount
        } else {
            target.incoming_stats.damage(target.level, attack.damage)
        };
        target.hp = (target.hp - damage).max(0);
        if let Some((trace, dispatch)) = timing.zip(dispatch) {
            trace.record(crate::timing::Sample {
                event: "npc_hit",
                space: Some(space),
                due: attack.hit_at,
                dispatch,
                applied: Instant::now(),
            });
        }
        let new_hp = target.hp;
        let max_hp = target.max_hp;
        let applied = before_hp - new_hp;
        let died = new_hp == 0 && before_hp > 0;
        let target_mailbox = target.mailbox.clone();

        if applied > 0 {
            eprintln!(
                "[Combat] NPC {}:{} (gid={:#x}) hit player {} for {} at npc=({:.0},{:.0},{:.0}) player=({:.0},{:.0},{:.0})",
                npc_hz_u16,
                npc_template_id,
                npc_gid,
                attack.target_id,
                applied,
                npc_xyz[0],
                npc_xyz[1],
                npc_xyz[2],
                target_xyz[0],
                target_xyz[1],
                target_xyz[2]
            );
            if let Ok(result) = (S_EACH_SKILL_RESULT {
                Source: npc_gid,
                Target: target_gid,
                TemplateId: npc_template_id,
                SkillId: attack.skill_id,
                OriginSkill: attack.skill_id,
                Id: hit_id,
                Value: applied,
                Type: 1,
                DamageType: 1,
                ..Default::default()
            })
            .encode()
            {
                broadcast_space(online, space, &result);
            }
            if let Ok(hp_pkt) = (S_CREATURE_CHANGE_HP {
                CurHp: new_hp,
                MaxHp: max_hp,
                Diff: -applied,
                Type: 0,
                Target: target_gid,
                Source: npc_gid,
                ..Default::default()
            })
            .encode()
            {
                broadcast_space(online, space, &hp_pkt);
            }
        }
        if died {
            if let Ok(life) = (S_CREATURE_LIFE {
                GameId: target_gid,
                X: target_xyz[0],
                Y: target_xyz[1],
                Z: target_xyz[2],
                Alive: false,
                Res: false,
            })
            .encode()
            {
                broadcast_space(online, space, &life);
            }
            if let Ok(revive_ui) = S_SHOW_REVIVE_UI::default().encode() {
                let _ = target_mailbox.try_send(revive_ui);
            }
            if let Ok(clear_aggro) = (S_NPC_TARGET_USER {
                Target: npc_gid,
                Status: 0,
            })
            .encode()
            {
                let _ = target_mailbox.try_send(clear_aggro);
            }
        }
        return died;
    }
    false
}

pub fn broadcast_space(online: &Online, space: WorldSpace, frame: &[u8]) {
    for player in online.players.values() {
        if space.contains_player(player.id, player.zone) {
            let _ = player.mailbox.try_send(frame.to_vec());
        }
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

/// Nearest living player within `radius_sq` that shares the NPC's world space and sees it.
/// `candidates` are the player IDs and positions in the NPC's zone, in player ID order, so ties
/// resolve to the lowest ID as a scan of the online map would.
fn nearest_perceiving<'a>(
    online: &'a Online,
    candidates: &[(i32, [f32; 3])],
    npc: &SpawnedNpc,
    radius_sq: f32,
) -> Option<(&'a Player, f32)> {
    candidates
        .iter()
        .map(|&(id, xyz)| (id, dist_sq_3d(npc.xyz, xyz)))
        .filter(|&(_, distance)| distance <= radius_sq)
        .filter_map(|(id, distance)| {
            online
                .players
                .get(&id)
                .filter(|p| {
                    npc.space.contains_player(p.id, p.zone)
                        && p.hp > 0
                        && p.visible_npcs.contains(&npc.game_id)
                })
                .map(|player| (player, distance))
        })
        .min_by(|a, b| a.1.total_cmp(&b.1))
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

#[cfg(test)]
mod tests {
    use super::*;
    use crate::online::Player;
    use tokio::sync::mpsc;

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
        players.lock().unwrap().players.insert(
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
                incoming_stats: Default::default(),
                mailbox,
                work_mailbox,
                avatar: Arc::new(S_SPAWN_USER::default()),
                heading: 0,
                displayed: Default::default(),
                companion: None,
                displayed_companions: Default::default(),
                pending_quest_share: None,
                visible_npcs: registry.npcs.keys().copied().collect(),
            },
        );
        let now = Instant::now();
        let future = now + Duration::from_secs(30);
        let queue = registry.impact_deadlines.as_mut().unwrap();
        for npc in registry.npcs.values_mut() {
            let cancelled = npc.space == WorldSpace::Solo(5, 3);
            npc.active_attack = Some(ActiveNpcAttack {
                target_id: 1,
                skill_id: 1101,
                action_id: if cancelled { 2 } else { 1 },
                hit_range: 100.0,
                damage: 10,
                power: 0.0,
                attacker: crate::damage::Attacker::npc(0, 0, 1, 0.0),
                hit_at: if cancelled { future } else { now },
                hit_applied: false,
                ends_at: future,
                end_xyz: npc.xyz,
                areas: Vec::new(),
                start_xyz: npc.xyz,
                heading: 0,
                motion: vec![(now, 0.0)],
                later_stages: Vec::new(),
                target_xyz: npc.xyz,
            });
            let scheduled = Reverse(ImpactDeadline {
                npc_id: npc.game_id,
                action_id: 1,
                at: now,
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
        assert_eq!(registry.next_impact_deadline(), Some(now));
        registry.dispatch_impacts(&players, None);
        registry.dispatch_impacts(&players, None);
        assert_eq!(registry.next_impact_deadline(), Some(future));
        assert_eq!(players.lock().unwrap().players[&1].hp, 90);
        let hit = inbox.try_recv().unwrap();
        assert_eq!(S_EACH_SKILL_RESULT::decode(&hit).unwrap().Value, 10);
        let hp = inbox.try_recv().unwrap();
        assert_eq!(S_CREATURE_CHANGE_HP::decode(&hp).unwrap().CurHp, 90);
        assert!(inbox.try_recv().is_err());
    }
}
