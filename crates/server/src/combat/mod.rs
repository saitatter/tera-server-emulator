// SPDX-License-Identifier: AGPL-3.0-only
use std::{
    collections::{HashMap, HashSet, VecDeque},
    io,
    sync::Arc,
    time::{Duration, Instant},
};

use tera_datacenter::{QuestNpc, RuntimeCatalog, SkillAnimSeq};
use tera_protocol::{
    opcode,
    packets::*,
    wire::{Packet, Record},
};

use crate::{
    dialog,
    fallbacks::{Fallback, PlayerReason},
    inventory,
    npcs::{GOLD_ITEM_ID, NpcStatus, WorldNpcs, npc_key_exp, npc_quest_key},
    persistence::{Database, with_database},
    quests::journal,
    social::system_message,
    vitals::Vitals,
    world::Visit,
};

mod hits;
pub(crate) mod loot;
mod revive;
mod skills;

use hits::*;
use loot::*;
use revive::*;
use skills::*;

const SKILL_TEMPLATE_MASK: u64 = 0x0FFF_FFFF;

#[derive(Default)]
pub struct CombatState {
    skill_cooldowns: HashMap<u32, VecDeque<Instant>>,
    shared_cooldowns: HashMap<i32, Instant>,
    active_skill: Option<ActiveSkill>,
    last_cast: Option<LastCast>,
    pending_hits: Vec<PendingHit>,
    /// Scheduled `S_START_USER_PROJECTILE` / `S_END_USER_PROJECTILE` packets for server-spawned
    /// `userslug` projectiles (e.g. Sorcerer Arcane Pulse).
    pending_projectiles: Vec<PendingProjectileEvent>,
    /// Caster abnormalities of the active skill: (action, abnormality, due time).
    pending_self_buffs: Vec<(u32, u32, tokio::time::Instant)>,
    /// Current class resource; `None` until first spent, so a fresh pool uses its initial value.
    stamina: Option<i32>,
    stamina_due: Option<tokio::time::Instant>,
    /// The pool does not regenerate before this time (the spending skill's
    /// `stRecoveryDelay`).
    stamina_recovers_at: Option<tokio::time::Instant>,
    /// NPCs whose boss gauge the client requested; damage updates keep the gauge current.
    boss_gauges: HashSet<u64>,
    in_combat: bool,
    last_combat_at: Option<tokio::time::Instant>,
    next_action_id: u32,
    next_hit_id: u32,
    next_projectile_id: u64,
    /// Targets accepted by `C_CAN_LOCKON_TARGET` for the current lock-on skill.
    locked_targets: Vec<u64>,
    /// Lock-on targets of the last targeted cast. Their distance was accepted at lock time, so
    /// impacts reach them wherever they stand.
    fired_locks: HashSet<u64>,
    /// GM switch: skills ignore their cooldowns.
    pub no_cooldown: bool,
}

impl CombatState {
    /// Forgets every running skill cooldown and returns the client skill IDs to reset.
    pub fn reset_cooldowns(&mut self) -> Vec<u64> {
        self.shared_cooldowns.clear();
        self.skill_cooldowns
            .drain()
            .map(|(skill, _)| encode_action_skill_id(skill))
            .collect()
    }
}

struct PendingProjectileEvent {
    due_at: tokio::time::Instant,
    /// When `Some(action_id)`, only fires if the caster is alive (or the launch already happened
    /// for `None`).
    action_id: Option<u32>,
    frame: Vec<u8>,
}

#[derive(Clone, Copy)]
struct PendingHit {
    due_at: tokio::time::Instant,
    action_id: u32,
    skill_id: u64,
    reach: Reach,
    spec: HitSpec,
    target: u64,
    /// Where the hit is measured from. A projectile keeps its launch point while the caster
    /// moves on; other impacts follow the caster.
    origin: Option<[f32; 3]>,
}

/// The area one impact reaches.
#[derive(Clone, Copy)]
struct Reach {
    range: f32,
    angle: f32,
    /// `MaxTargets` of the impact's widest area.
    max_targets: usize,
    /// A projectile hits only the NPC it collided with: no area search follows when that
    /// target is gone, and the hit lands even after the caster's action ended.
    explicit_only: bool,
}

impl Reach {
    const DEFAULT_MAX_TARGETS: usize = 8;

    fn area(range: f32, angle: f32, max_targets: i32) -> Self {
        Self {
            range,
            angle,
            max_targets: usize::try_from(max_targets)
                .ok()
                .filter(|&n| n > 0)
                .unwrap_or(Self::DEFAULT_MAX_TARGETS),
            explicit_only: false,
        }
    }
}

/// Damage inputs of one skill impact.
#[derive(Clone, Copy)]
struct HitSpec {
    /// `totalAtk × Effect@atk`; zero when the catalog lacks it.
    power: f64,
    physical_factor: f32,
    magical_factor: f32,
    damage_type: tera_datacenter::DamageType,
    /// Estimate used without authored power.
    legacy_multiplier: f32,
    legacy_crit_bp: u32,
    /// Catalog delay before attack-speed and projectile travel adjustments.
    targeting_ms: u32,
    /// Index of `<Targeting>` in `<TargetingList>` (used for client reaction/air-reaction lookup).
    targeting_index: i32,
}

impl HitSpec {
    fn new(
        skill: Option<&tera_datacenter::PlayerSkill>,
        power: f64,
        legacy_multiplier: f32,
        targeting_ms: u32,
    ) -> Self {
        Self {
            power,
            physical_factor: skill.map_or(1.0, |s| s.physical_factor),
            magical_factor: skill.map_or(1.0, |s| s.magical_factor),
            damage_type: skill.map_or_else(Default::default, |s| s.damage_type),
            legacy_multiplier,
            legacy_crit_bp: skill.map_or(2500, |s| s.critical_chance_basis_points),
            targeting_ms,
            targeting_index: 0,
        }
    }

    fn with_targeting(mut self, index: usize) -> Self {
        self.targeting_index = index as i32;
        self
    }
}

#[derive(Clone)]
struct ActiveSkill {
    action_id: u32,
    skill_id: u64,
    /// Skill the client asked for; differs from `skill_id` when a `change` skill redirected.
    requested_skill_id: u64,
    origin: [f32; 3],
    stage: u32,
    started_at: tokio::time::Instant,
    next_stage_at: tokio::time::Instant,
    stage_durations_ms: Vec<i32>,
    invincible_ms: i32,
    speed: f32,
    moving: bool,
    moves_caster: bool,
    root_motion_distance: f32,
    stage_anim_seqs: Vec<Vec<SkillAnimSeq>>,
    dest: [f32; 3],
    target: u64,
    pressed: bool,
    hit_targets: HashSet<u64>,
    /// Stamina a held block spends, with the time of its next charge.
    stamina_drain: Option<(tera_datacenter::StaminaDrain, tokio::time::Instant)>,
    /// `stRecoveryDelay` of the skill, applied after each drain charge.
    stamina_recovery_delay_ms: u32,
}

struct LastCast {
    button_id: u32,
    skill_id: u32,
    ready_at: tokio::time::Instant,
    expires_at: tokio::time::Instant,
}

impl CombatState {
    pub fn clear_skill_connection(&mut self) {
        self.last_cast = None;
    }

    /// Current and maximum class resource for `pool`.
    pub fn stamina(&self, pool: Option<tera_assets::ClassResource>) -> (i32, i32) {
        pool.map_or((0, 0), |pool| {
            let current = self.stamina.unwrap_or_else(|| pool.initial());
            (current.clamp(0, pool.max), pool.max)
        })
    }

    pub fn in_combat(&self) -> bool {
        self.in_combat
    }

    /// Spends `amount` of the class resource and holds regeneration for `recovery_delay_ms`.
    fn spend_stamina(
        &mut self,
        pool: Option<tera_assets::ClassResource>,
        amount: i32,
        recovery_delay_ms: u32,
    ) -> io::Result<Vec<u8>> {
        let (current, max) = self.stamina(pool);
        let remaining = current - amount;
        self.stamina = Some(remaining);
        let now = tokio::time::Instant::now();
        if recovery_delay_ms > 0 {
            let until = now + Duration::from_millis(u64::from(recovery_delay_ms));
            self.stamina_recovers_at =
                Some(self.stamina_recovers_at.map_or(until, |at| at.max(until)));
        }
        if self.stamina_due.is_none()
            && let Some(pool) = pool
            && pool.recovery_per_tick() > 0
        {
            self.stamina_due = Some(now + Duration::from_millis(pool.tick_ms.max(1)));
        }
        stamina_frame(remaining, max)
    }

    pub fn deadline(&self) -> Option<tokio::time::Instant> {
        let action = self.active_skill.as_ref().map(|a| {
            a.stamina_drain
                .map_or(a.next_stage_at, |(_, due)| due.min(a.next_stage_at))
        });
        let hit = self.pending_hits.iter().map(|h| h.due_at).min();
        let stance = if self.in_combat && self.active_skill.is_none() {
            self.last_combat_at.map(|t| t + combat_timeout())
        } else {
            None
        };
        [
            action,
            hit,
            self.pending_projectiles.iter().map(|p| p.due_at).min(),
            stance,
            self.pending_self_buffs.iter().map(|&(_, _, due)| due).min(),
            self.stamina_due,
        ]
        .into_iter()
        .flatten()
        .min()
    }
}

/// Time without combat actions before the stance ends (`UserCombatStatus@timeoutOnPve`).
fn combat_timeout() -> Duration {
    Duration::from_millis(tera_assets::constant("combat_timeout_pve_ms") as u64)
}

fn stamina_frame(current: i32, max: i32) -> io::Result<Vec<u8>> {
    S_PLAYER_CHANGE_STAMINA {
        Current: current,
        Max: max,
        ..Default::default()
    }
    .encode()
}

struct SkillCast {
    skill_id: u64,
    xyz: [f32; 3],
    heading: i16,
    moving: bool,
    dest: [f32; 3],
    target: u64,
    held_input: bool,
    /// Lock-on targets of a targeted cast; each receives the skill's impacts.
    targets: Vec<u64>,
}

fn to_wire_anim_seq(stages: &[Vec<SkillAnimSeq>], stage_index: usize) -> Vec<ActionStageAnimSeq> {
    let Some(seqs) = stages.get(stage_index) else {
        return Vec::new();
    };
    if !seqs.iter().any(|s| s.distance.abs() > 0.01) {
        return Vec::new();
    }
    seqs.iter()
        .map(|s| ActionStageAnimSeq {
            Duration: s.duration_ms,
            XyRate: s.xy_rate,
            ZRate: s.z_rate,
            Distance: s.distance,
        })
        .collect()
}

fn stage_delay_ms(stage_durations: &[i32], stage_index: usize, invincible_ms: i32) -> u64 {
    let raw = stage_durations.get(stage_index).copied().unwrap_or(700);
    let is_last = stage_index + 1 >= stage_durations.len();
    let effective = if is_last { raw.max(invincible_ms) } else { raw };
    effective.clamp(150, 10_000) as u64
}

pub async fn tick(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    npcs: WorldNpcs,
    visit: &mut Visit,
    timing: Option<&crate::timing::Trace>,
) -> io::Result<Vec<Vec<u8>>> {
    let now = tokio::time::Instant::now();
    let mut frames = Vec::new();

    if let Some(due) = visit.combat.stamina_due
        && due <= now
    {
        let pool = visit.class_resource();
        let (previous, max) = visit.stamina();
        let per_tick = pool.map_or(0, |pool| pool.recovery_per_tick());
        // A recent spend holds regeneration back; the pool ticks again once the delay ends.
        let held_until = visit
            .combat
            .stamina_recovers_at
            .filter(|&until| until > now);
        let current = if held_until.is_some() {
            previous
        } else if visit.vitals().hp > 0 {
            (previous + per_tick).min(max)
        } else {
            previous
        };
        visit.combat.stamina = Some(current);
        visit.combat.stamina_due = pool.filter(|_| current < max && per_tick > 0).map(|pool| {
            let next = now + Duration::from_millis(pool.tick_ms.max(1));
            held_until.map_or(next, |until| until.max(next))
        });
        if current != previous {
            frames.push(stamina_frame(current, max)?);
        }
    }
    if visit
        .combat
        .pending_self_buffs
        .iter()
        .any(|&(_, _, due)| due <= now)
    {
        let (due, pending): (Vec<_>, Vec<_>) = visit
            .combat
            .pending_self_buffs
            .drain(..)
            .partition(|&(_, _, due)| due <= now);
        visit.combat.pending_self_buffs = pending;
        for (action_id, abnormality, _) in due {
            // A cancelled action does not reach its targeting time.
            if visit.vitals().hp > 0
                && visit
                    .combat
                    .active_skill
                    .as_ref()
                    .is_some_and(|action| action.action_id == action_id)
                && let Some(duration) = catalog.abnormality_duration(abnormality)
            {
                frames.extend(visit.apply_abnormality(abnormality, duration)?);
            }
        }
    }

    if visit
        .combat
        .pending_projectiles
        .iter()
        .any(|p| p.due_at <= now)
    {
        let mut remaining = Vec::new();
        let mut due = Vec::new();
        for event in visit.combat.pending_projectiles.drain(..) {
            if event.due_at <= now {
                due.push(event);
            } else {
                remaining.push(event);
            }
        }
        visit.combat.pending_projectiles = remaining;
        let active_id = visit.combat.active_skill.as_ref().map(|a| a.action_id);
        for event in due {
            if let Some(action_id) = event.action_id
                && (visit.vitals().hp <= 0 || active_id != Some(action_id))
            {
                continue;
            }
            visit.broadcast_space_except(&event.frame);
            frames.push(event.frame);
        }
    }

    // 1. Resolve any delayed skill impacts whose windup time has elapsed.
    if visit.combat.pending_hits.iter().any(|h| h.due_at <= now) {
        let mut remaining = Vec::new();
        let mut due = Vec::new();
        for hit in visit.combat.pending_hits.drain(..) {
            if hit.due_at <= now {
                due.push(hit);
            } else {
                remaining.push(hit);
            }
        }
        visit.combat.pending_hits = remaining;
        let active_id = visit.combat.active_skill.as_ref().map(|a| a.action_id);
        for hit in due {
            if visit.vitals().hp <= 0
                || (!hit.reach.explicit_only && active_id != Some(hit.action_id))
            {
                continue;
            }
            let (_, location) = visit.location();
            let xyz = hit.origin.unwrap_or(location);
            let heading = visit.heading();
            frames.extend(
                resolve_skill_hits(
                    db.clone(),
                    catalog.clone(),
                    npcs.clone(),
                    visit,
                    Some(hit.action_id),
                    hit.skill_id,
                    xyz,
                    heading,
                    hit.reach,
                    hit.spec,
                    hit.target,
                    timing.map(|trace| (trace, hit.due_at.into_std(), std::time::Instant::now())),
                )
                .await?,
            );
        }
    }

    // A held block spends stamina at each authored interval and breaks when the pool cannot
    // pay the next charge.
    let mut out_of_stamina = false;
    if let Some(active) = visit.combat.active_skill.as_ref()
        && let Some((drain, due)) = active.stamina_drain
        && due <= now
    {
        let recovery_delay_ms = active.stamina_recovery_delay_ms;
        let pool = visit.class_resource();
        let (current, max) = visit.stamina();
        if max > 0 && current >= drain.amount {
            frames.push(
                visit
                    .combat
                    .spend_stamina(pool, drain.amount, recovery_delay_ms)?,
            );
            if let Some(active) = visit.combat.active_skill.as_mut() {
                active.stamina_drain = Some((
                    drain,
                    due + Duration::from_millis(u64::from(drain.interval_ms.max(1))),
                ));
            }
        } else {
            out_of_stamina = true;
        }
    }

    if let Some(active) = visit.combat.active_skill.as_mut()
        && (now >= active.next_stage_at || out_of_stamina)
    {
        let next_index = (active.stage as usize) + 1;
        if next_index < active.stage_durations_ms.len() && !active.pressed && !out_of_stamina {
            active.stage = next_index as u32;
            let delay =
                stage_delay_ms(&active.stage_durations_ms, next_index, active.invincible_ms);
            active.next_stage_at = now + Duration::from_millis(delay);
            let anim_seq = to_wire_anim_seq(&active.stage_anim_seqs, next_index);
            let skill_id = active.skill_id;
            let stage = active.stage;
            let action_id = active.action_id;
            let moving = active.moving;
            let dest = active.dest;
            let target = active.target;
            let speed = active.speed;
            let (_, [x, y, z]) = visit.location();
            let stage_pkt = S_ACTION_STAGE {
                AnimSeq: anim_seq,
                GameId: visit.game_id(),
                X: x,
                Y: y,
                Z: z,
                Heading: visit.heading(),
                TemplateId: visit.template_id(),
                SkillId: skill_id,
                Stage: stage,
                Speed: speed,
                ProjectileSpeed: 1.0,
                ActionId: action_id,
                EffectScale: 1.0,
                Moving: moving,
                DestX: dest[0],
                DestY: dest[1],
                DestZ: dest[2],
                Target: target,
            }
            .encode()?;
            visit.broadcast_space_except(&stage_pkt);
            frames.push(stage_pkt);
        } else {
            let finished = visit.combat.active_skill.take().unwrap();
            visit.set_block_stance(None);
            let (_, current_xyz) = visit.location();
            if finished.moves_caster && dist_sq(finished.origin, current_xyz) < 25.0 {
                let dest_dist_sq = dist_sq(finished.origin, finished.dest);
                if (100.0..=800.0 * 800.0).contains(&dest_dist_sq) && is_valid_coord(finished.dest)
                {
                    visit.set_action_position(finished.dest, visit.heading());
                } else if (10.0..=800.0).contains(&finished.root_motion_distance.abs()) {
                    let rad = f32::from(visit.heading()) * (std::f32::consts::PI / 32768.0);
                    let end_xyz = [
                        current_xyz[0] + rad.cos() * finished.root_motion_distance,
                        current_xyz[1] + rad.sin() * finished.root_motion_distance,
                        current_xyz[2],
                    ];
                    visit.set_action_position(end_xyz, visit.heading());
                }
            }
            let (_, [x, y, z]) = visit.location();
            let end = S_ACTION_END {
                GameId: visit.game_id(),
                X: x,
                Y: y,
                Z: z,
                Heading: visit.heading(),
                TemplateId: visit.template_id(),
                SkillId: finished.skill_id,
                Type: 0,
                ActionId: finished.action_id,
            }
            .encode()?;
            visit.broadcast_space_except(&end);
            frames.push(end);
        }
    }
    if visit.combat.in_combat
        && visit.combat.active_skill.is_none()
        && visit
            .combat
            .last_combat_at
            .is_some_and(|t| now >= t + combat_timeout())
    {
        if npcs.lock().has_aggro_on(visit.character().Id) {
            visit.combat.last_combat_at = Some(now);
        } else {
            let speed_was_buffed = visit.combat_speed_bonus() != 0;
            visit.combat.in_combat = false;
            visit.combat.last_combat_at = None;
            let stance = S_USER_STATUS {
                GameId: visit.game_id(),
                Status: 0,
                BySkill: false,
            }
            .encode()?;
            visit.broadcast_space_except(&stance);
            frames.push(stance);
            if speed_was_buffed {
                frames.push(visit.build_stat_update().encode()?);
            }
        }
    }
    Ok(frames)
}

fn encode_action_skill_id(skill_id: u32) -> u64 {
    (1u64 << 28) | u64::from(skill_id & SKILL_TEMPLATE_MASK as u32)
}

fn compute_hp_level(hp: i64, max_hp: i64) -> i32 {
    if max_hp <= 0 || hp <= 0 {
        return 0;
    }
    ((hp * 5 + max_hp - 1) / max_hp).clamp(1, 5) as i32
}

fn is_valid_coord(xyz: [f32; 3]) -> bool {
    xyz.iter().all(|v| v.is_finite() && v.abs() <= 1_000_000.0)
        && !(xyz[0].abs() < 1.0 && xyz[1].abs() < 1.0)
}

pub async fn dispatch(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    npcs: WorldNpcs,
    visit: &mut Visit,
    code: u16,
    packet: &[u8],
) -> io::Result<Vec<Vec<u8>>> {
    match code {
        opcode::C_SET_TARGET_INFO => {
            let req = C_SET_TARGET_INFO::decode(packet)?;
            let space = visit.world_space();
            let Some((hp, max_hp, enemy)) = npcs.lock().npc_hp(space, req.Target) else {
                return Ok(Vec::new());
            };
            Ok(vec![
                S_SHOW_HP {
                    GameId: req.Target,
                    CurHp: hp,
                    MaxHp: max_hp,
                    Enemy: enemy,
                    ..Default::default()
                }
                .encode()?,
            ])
        }
        opcode::C_REQUEST_BOSS_GAGE_INFO => {
            let req = C_REQUEST_BOSS_GAGE_INFO::decode(packet)?;
            if !visit.visible_npcs.contains(&req.GameId) {
                return Ok(Vec::new());
            }
            let space = visit.world_space();
            let npcs = npcs.lock();
            let (Some((hp, max_hp, _)), Some(key)) = (
                npcs.npc_hp(space, req.GameId),
                npcs.npc_key(space, req.GameId),
            ) else {
                return Ok(Vec::new());
            };
            visit.combat.boss_gauges.insert(req.GameId);
            let mut frames = vec![
                S_BOSS_GAGE_INFO {
                    GameId: req.GameId,
                    HuntingZoneId: u32::from(key.hunting_zone_id),
                    TemplateId: key.template_id,
                    Target: npcs.npc_target_game_id(space, req.GameId),
                    CurHp: hp,
                    MaxHp: max_hp,
                    Unk3: 1,
                    ..Default::default()
                }
                .encode()?,
            ];
            if let Some(frame) = boss_gauge_stack(req.GameId, key, hp, max_hp)? {
                frames.push(frame);
            }
            Ok(frames)
        }
        opcode::C_CAN_LOCKON_TARGET => handle_lockon(npcs, visit, packet),
        opcode::C_CANCEL_LOCKON_TARGET => {
            let req = C_CANCEL_LOCKON_TARGET::decode(packet)?;
            visit.combat.locked_targets.retain(|&id| id != req.Target);
            Ok(Vec::new())
        }
        opcode::C_TRY_LOOT_DROPITEM => handle_loot(db, catalog, npcs, visit, packet).await,
        opcode::C_REVIVE_NOW => handle_revive(db, catalog, visit, packet).await,
        opcode::C_CANCEL_REVIVE => {
            C_CANCEL_REVIVE::decode(packet)?;
            if visit.vitals().hp > 0 {
                return Ok(Vec::new());
            }
            Ok(vec![S_SHOW_DEAD_UI::default().encode()?])
        }
        opcode::C_REQUEST_ABNORMALITY_TOOLTIP_VALUE => {
            let request = C_REQUEST_ABNORMALITY_TOOLTIP_VALUE::decode(packet)?;
            if !visit.can_inspect_abnormality(request.Target, request.Id) {
                return Ok(Vec::new());
            }
            let values = catalog
                .abnormality_tooltip_values(request.Id)
                .iter()
                .map(|entry| AbnormalityValue {
                    Type: entry.effect_type,
                    Value: entry.value,
                })
                .collect();
            Ok(vec![
                S_ABNORMALITY_TOOLTIP_VALUE {
                    Target: request.Target,
                    Id: request.Id,
                    Values: values,
                }
                .encode()?,
            ])
        }
        opcode::C_CANCEL_SKILL => handle_cancel_skill(visit, packet),
        opcode::C_NOTIFY_LOCATION_IN_ACTION | opcode::C_NOTIFY_LOCATION_IN_DASH => {
            handle_action_location(visit, packet)
        }
        opcode::C_START_SKILL => {
            let req = C_START_SKILL::decode(packet)?;
            play_skill(
                db,
                catalog,
                npcs,
                visit,
                SkillCast {
                    skill_id: req.SkillId,
                    xyz: [req.X, req.Y, req.Z],
                    heading: req.Heading,
                    moving: req.Moving,
                    dest: [req.DestX, req.DestY, req.DestZ],
                    target: req.Target,
                    held_input: false,
                    targets: Vec::new(),
                },
            )
            .await
        }
        opcode::C_START_INSTANCE_SKILL => {
            let req = C_START_INSTANCE_SKILL::decode(packet)?;
            let target = req
                .Targets
                .iter()
                .find(|t| t.GameId != 0 && t.GameId != visit.game_id())
                .map_or(0, |t| t.GameId);
            let dest = req
                .Endpoints
                .iter()
                .find(|p| is_valid_coord([p.X, p.Y, p.Z]))
                .map_or([req.X, req.Y, req.Z], |p| [p.X, p.Y, p.Z]);
            play_skill(
                db,
                catalog,
                npcs,
                visit,
                SkillCast {
                    skill_id: req.SkillId,
                    xyz: [req.X, req.Y, req.Z],
                    heading: req.Heading,
                    moving: false,
                    dest,
                    target,
                    held_input: false,
                    targets: Vec::new(),
                },
            )
            .await
        }
        opcode::C_START_INSTANCE_SKILL_EX => {
            let req = C_START_INSTANCE_SKILL_EX::decode(packet)?;
            play_skill(
                db,
                catalog,
                npcs,
                visit,
                SkillCast {
                    skill_id: req.SkillId,
                    xyz: [req.X, req.Y, req.Z],
                    heading: req.Heading,
                    moving: false,
                    dest: [req.DestX, req.DestY, req.DestZ],
                    target: 0,
                    held_input: false,
                    targets: Vec::new(),
                },
            )
            .await
        }
        opcode::C_START_COMBO_INSTANT_SKILL => {
            let req = C_START_COMBO_INSTANT_SKILL::decode(packet)?;
            let target = req
                .Targets
                .iter()
                .find(|t| t.GameId != 0 && t.GameId != visit.game_id())
                .map_or(0, |t| t.GameId);
            let dest = req
                .Endpoints
                .iter()
                .find(|p| is_valid_coord([p.X, p.Y, p.Z]))
                .map_or([req.X, req.Y, req.Z], |p| [p.X, p.Y, p.Z]);
            play_skill(
                db,
                catalog,
                npcs,
                visit,
                SkillCast {
                    skill_id: req.SkillId,
                    xyz: [req.X, req.Y, req.Z],
                    heading: req.Heading,
                    moving: false,
                    dest,
                    target,
                    held_input: false,
                    targets: Vec::new(),
                },
            )
            .await
        }
        opcode::C_START_TARGETED_SKILL => {
            let req = C_START_TARGETED_SKILL::decode(packet)?;
            // The historical server fires a lock-on skill at the targets it accepted.
            let locked = std::mem::take(&mut visit.combat.locked_targets);
            let mut targets: Vec<u64> = req
                .Targets
                .iter()
                .map(|t| t.GameId)
                .filter(|id| *id != 0 && (locked.is_empty() || locked.contains(id)))
                .collect();
            targets.dedup();
            visit.combat.fired_locks = if locked.is_empty() {
                HashSet::new()
            } else {
                targets.iter().copied().collect()
            };
            let target = targets.first().copied().unwrap_or(0);
            play_skill(
                db,
                catalog,
                npcs,
                visit,
                SkillCast {
                    skill_id: req.SkillId,
                    xyz: [req.X, req.Y, req.Z],
                    heading: req.Heading,
                    moving: false,
                    dest: [req.DestX, req.DestY, req.DestZ],
                    target,
                    held_input: false,
                    targets,
                },
            )
            .await
        }
        opcode::C_PRESS_SKILL => {
            if packet.len() < 35 {
                return Ok(Vec::new());
            }
            let req = C_PRESS_SKILL::decode(packet)?;
            if !req.Press {
                return handle_release_press_skill(db, catalog, npcs, visit, &req).await;
            }
            play_skill(
                db,
                catalog,
                npcs,
                visit,
                SkillCast {
                    skill_id: req.SkillId,
                    xyz: [req.X, req.Y, req.Z],
                    heading: req.Heading,
                    moving: false,
                    dest: [req.X, req.Y, req.Z],
                    target: 0,
                    held_input: true,
                    targets: Vec::new(),
                },
            )
            .await
        }
        opcode::C_NOTIMELINE_SKILL => {
            let skill_id = if packet.len() >= 20 {
                u64::read(packet, &mut 12)?
            } else {
                C_NOTIMELINE_SKILL::decode(packet)?.SkillId
            };
            let (_, xyz) = visit.location();
            let heading = visit.heading();
            play_skill(
                db,
                catalog,
                npcs,
                visit,
                SkillCast {
                    skill_id,
                    xyz,
                    heading,
                    moving: false,
                    dest: xyz,
                    target: 0,
                    held_input: false,
                    targets: Vec::new(),
                },
            )
            .await
        }
        _ => Ok(Vec::new()),
    }
}

fn dist_sq(a: [f32; 3], b: [f32; 3]) -> f32 {
    let dx = a[0] - b[0];
    let dy = a[1] - b[1];
    let dz = a[2] - b[2];
    dx * dx + dy * dy + dz * dz
}
