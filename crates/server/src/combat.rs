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
    social::system_chat,
    vitals::Vitals,
    world::Visit,
};

const SKILL_TEMPLATE_MASK: u64 = 0x0FFF_FFFF;

#[derive(Default)]
pub struct CombatState {
    skill_cooldowns: HashMap<u32, VecDeque<Instant>>,
    shared_cooldowns: HashMap<i32, Instant>,
    active_skill: Option<ActiveSkill>,
    last_cast: Option<LastCast>,
    pending_hits: Vec<PendingHit>,
    /// Caster abnormalities of the active skill: (action, abnormality, due time).
    pending_self_buffs: Vec<(u32, u32, tokio::time::Instant)>,
    /// Current class resource; `None` until first spent, so a fresh pool uses its initial value.
    stamina: Option<i32>,
    stamina_due: Option<tokio::time::Instant>,
    /// NPCs whose boss gauge the client requested; damage updates keep the gauge current.
    boss_gauges: HashSet<u64>,
    in_combat: bool,
    last_combat_at: Option<tokio::time::Instant>,
    next_action_id: u32,
    next_hit_id: u32,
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

#[derive(Clone, Copy)]
struct PendingHit {
    due_at: tokio::time::Instant,
    action_id: u32,
    skill_id: u64,
    range: f32,
    angle: f32,
    spec: HitSpec,
    target: u64,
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
}

impl HitSpec {
    fn new(
        skill: Option<&tera_datacenter::PlayerSkill>,
        power: f64,
        legacy_multiplier: f32,
    ) -> Self {
        Self {
            power,
            physical_factor: skill.map_or(1.0, |s| s.physical_factor),
            magical_factor: skill.map_or(1.0, |s| s.magical_factor),
            damage_type: skill.map_or_else(Default::default, |s| s.damage_type),
            legacy_multiplier,
            legacy_crit_bp: skill.map_or(2500, |s| s.critical_chance_basis_points),
        }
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
    moving: bool,
    moves_caster: bool,
    root_motion_distance: f32,
    stage_anim_seqs: Vec<Vec<SkillAnimSeq>>,
    dest: [f32; 3],
    target: u64,
    pressed: bool,
    hit_targets: HashSet<u64>,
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

    pub fn deadline(&self) -> Option<tokio::time::Instant> {
        let action = self.active_skill.as_ref().map(|a| a.next_stage_at);
        let hit = self.pending_hits.iter().map(|h| h.due_at).min();
        let stance = if self.in_combat && self.active_skill.is_none() {
            self.last_combat_at.map(|t| t + combat_timeout())
        } else {
            None
        };
        [
            action,
            hit,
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
        let current = if visit.vitals().hp > 0 {
            (previous + per_tick).min(max)
        } else {
            previous
        };
        visit.combat.stamina = Some(current);
        visit.combat.stamina_due = pool
            .filter(|_| current < max && per_tick > 0)
            .map(|pool| now + Duration::from_millis(pool.tick_ms.max(1)));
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
            if visit.vitals().hp <= 0 || active_id != Some(hit.action_id) {
                continue;
            }
            let (_, xyz) = visit.location();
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
                    hit.range,
                    hit.angle,
                    hit.spec,
                    hit.target,
                    timing.map(|trace| (trace, hit.due_at.into_std(), std::time::Instant::now())),
                )
                .await?,
            );
        }
    }

    if let Some(active) = visit.combat.active_skill.as_mut()
        && now >= active.next_stage_at
    {
        let next_index = (active.stage as usize) + 1;
        if next_index < active.stage_durations_ms.len() && !active.pressed {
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
                Speed: 1.0,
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
        if npcs.lock().unwrap().has_aggro_on(visit.character().Id) {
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
            let Some((hp, max_hp, enemy)) = npcs.lock().unwrap().npc_hp(space, req.Target) else {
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
            let npcs = npcs.lock().unwrap();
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
        opcode::C_REVIVE_NOW => handle_revive(db, visit, packet).await,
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

async fn handle_release_press_skill(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    npcs: WorldNpcs,
    visit: &mut Visit,
    req: &C_PRESS_SKILL,
) -> io::Result<Vec<Vec<u8>>> {
    let Some(active) = visit.combat.active_skill.as_ref() else {
        return Ok(Vec::new());
    };
    let released = req.SkillId & SKILL_TEMPLATE_MASK;
    if !active.pressed
        || ((active.skill_id & SKILL_TEMPLATE_MASK) != released
            && (active.requested_skill_id & SKILL_TEMPLATE_MASK) != released)
    {
        return Ok(Vec::new());
    }
    let finished = visit.combat.active_skill.take().unwrap();
    let (_, current_xyz) = visit.location();
    let req_xyz = [req.X, req.Y, req.Z];
    if is_valid_coord(req_xyz) && dist_sq(req_xyz, current_xyz) <= 1500.0 * 1500.0 {
        visit.set_action_position(req_xyz, req.Heading);
    }
    visit.combat.last_combat_at = Some(tokio::time::Instant::now());
    let (_, xyz) = visit.location();
    let heading = visit.heading();
    let template_id = visit.template_id();
    let player_skill_id = (finished.skill_id & SKILL_TEMPLATE_MASK) as u32;
    let skill_info = catalog
        .combat
        .player_skill(template_id, player_skill_id)
        .cloned();
    let mut frames = Vec::new();
    if let Some(info) = skill_info
        .as_ref()
        .filter(|s| s.hit_on_release && !s.is_non_damaging)
    {
        // Charge skills (e.g. Berserker Thunder Strike 30100 -> 30110..30113, Lethal Strike 100100 -> 100110)
        // chain into their +10 (+ overcharge tier) release swing skill when present in the catalog.
        let held_ms = tokio::time::Instant::now()
            .saturating_duration_since(finished.started_at)
            .as_millis() as u32;
        let max_tier = (held_ms / 600).min(3);
        let release_skill_id = (0..=max_tier)
            .rev()
            .map(|tier| player_skill_id + 10 + tier)
            .find(|&id| catalog.combat.player_skill(template_id, id).is_some());
        if let Some(release_id) = release_skill_id {
            let cancel_charge = S_ACTION_END {
                GameId: visit.game_id(),
                X: xyz[0],
                Y: xyz[1],
                Z: xyz[2],
                Heading: heading,
                TemplateId: template_id,
                SkillId: finished.skill_id,
                Type: 4,
                ActionId: finished.action_id,
            }
            .encode()?;
            visit.broadcast_space_except(&cancel_charge);
            frames.push(cancel_charge);
            frames.extend(
                play_skill(
                    db,
                    catalog,
                    npcs,
                    visit,
                    SkillCast {
                        skill_id: encode_action_skill_id(release_id),
                        xyz,
                        heading,
                        moving: false,
                        dest: xyz,
                        target: 0,
                        held_input: false,
                        targets: Vec::new(),
                    },
                )
                .await?,
            );
            return Ok(frames);
        }
        let range = if info.attack_range > 0.0 {
            info.attack_range
        } else {
            240.0
        };
        let skill_factor = info
            .physical_factor
            .max(info.magical_factor)
            .clamp(0.5, 4.0);
        let mult = (if info.damage_multiplier > 0.0 {
            info.damage_multiplier
        } else {
            1.0
        }) * skill_factor;
        frames.extend(
            resolve_skill_hits(
                db.clone(),
                catalog.clone(),
                npcs.clone(),
                visit,
                None,
                finished.skill_id,
                xyz,
                heading,
                range,
                info.attack_angle,
                HitSpec::new(
                    Some(info),
                    info.impacts
                        .iter()
                        .map(|impact| impact.power)
                        .fold(0.0, f64::max),
                    mult,
                ),
                0,
                None,
            )
            .await?,
        );
    }
    let end = S_ACTION_END {
        GameId: visit.game_id(),
        X: xyz[0],
        Y: xyz[1],
        Z: xyz[2],
        Heading: heading,
        TemplateId: template_id,
        SkillId: finished.skill_id,
        Type: 0,
        ActionId: finished.action_id,
    }
    .encode()?;
    visit.broadcast_space_except(&end);
    frames.push(end);
    Ok(frames)
}

/// Most targets one lock-on skill can hold; the client enforces each skill's own limit.
const MAX_LOCKED_TARGETS: usize = 16;

/// Accepts a lock-on target the caster can see: a living enemy NPC, or a player in the same
/// space for supportive lock-ons. A target is locked once.
fn handle_lockon(npcs: WorldNpcs, visit: &mut Visit, packet: &[u8]) -> io::Result<Vec<Vec<u8>>> {
    let req = C_CAN_LOCKON_TARGET::decode(packet)?;
    let space = visit.world_space();
    let target = req.Target;
    let valid_npc = visit.visible_npcs.contains(&target)
        && npcs
            .lock()
            .unwrap()
            .npc_hp(space, target)
            .is_some_and(|(hp, _, enemy)| hp > 0 && enemy);
    let valid_player = target == visit.game_id() || visit.sees_player(target);
    let success = visit.vitals().hp > 0
        && (valid_npc || valid_player)
        && !visit.combat.locked_targets.contains(&target)
        && visit.combat.locked_targets.len() < MAX_LOCKED_TARGETS;
    if success {
        visit.combat.locked_targets.push(target);
    }
    Ok(vec![
        S_CAN_LOCKON_TARGET {
            Target: target,
            Unk: req.Unk,
            SkillId: req.SkillId,
            Success: success,
        }
        .encode()?,
    ])
}

fn handle_cancel_skill(visit: &mut Visit, packet: &[u8]) -> io::Result<Vec<Vec<u8>>> {
    if packet.len() != 24 {
        return Ok(Vec::new());
    }
    let req = C_CANCEL_SKILL::decode(packet)?;
    let Some(active) = visit.combat.active_skill.as_ref() else {
        return Ok(Vec::new());
    };
    if active.skill_id != req.SkillId && active.requested_skill_id != req.SkillId {
        return Ok(Vec::new());
    }
    let active = visit.combat.active_skill.take().unwrap();
    visit
        .combat
        .pending_hits
        .retain(|h| h.action_id != active.action_id);
    let (_, [x, y, z]) = visit.location();
    let end = S_ACTION_END {
        GameId: visit.game_id(),
        X: x,
        Y: y,
        Z: z,
        Heading: visit.heading(),
        TemplateId: visit.template_id(),
        SkillId: active.skill_id,
        Type: req.Type,
        ActionId: active.action_id,
    }
    .encode()?;
    visit.broadcast_space_except(&end);
    Ok(vec![end])
}

fn handle_action_location(visit: &mut Visit, packet: &[u8]) -> io::Result<Vec<Vec<u8>>> {
    if visit.vitals().hp <= 0 || packet.len() < 30 {
        return Ok(Vec::new());
    }
    let Some(active) = visit.combat.active_skill.as_ref() else {
        return Ok(Vec::new());
    };
    let expected = active.skill_id & SKILL_TEMPLATE_MASK;
    let active_stage = active.stage;
    let active_origin = active.origin;
    let offset = if (u64::read(packet, &mut 4)? & SKILL_TEMPLATE_MASK) == expected {
        4
    } else if packet.len() >= 38 && (u64::read(packet, &mut 12)? & SKILL_TEMPLATE_MASK) == expected
    {
        12
    } else {
        return Ok(Vec::new());
    };
    let mut cursor = offset + 8;
    let stage = u32::read(packet, &mut cursor)?;
    if stage != active_stage {
        return Ok(Vec::new());
    }
    let x = f32::read(packet, &mut cursor)?;
    let y = f32::read(packet, &mut cursor)?;
    let z = f32::read(packet, &mut cursor)?;
    let heading = i16::read(packet, &mut cursor)?;
    let dx = x - active_origin[0];
    let dy = y - active_origin[1];
    let dz = z - active_origin[2];
    if !is_valid_coord([x, y, z]) || dx * dx + dy * dy + dz * dz > 800.0 * 800.0 {
        return Ok(Vec::new());
    }
    visit.set_action_position([x, y, z], heading);
    let update = S_USER_LOCATION_IN_ACTION {
        GameId: visit.game_id(),
        X: x,
        Y: y,
        Z: z,
        Heading: heading,
    }
    .encode()?;
    visit.broadcast_space_except(&update);
    Ok(Vec::new())
}

async fn handle_revive(db: Database, visit: &mut Visit, packet: &[u8]) -> io::Result<Vec<Vec<u8>>> {
    let _req = C_REVIVE_NOW::decode(packet)?;
    let current = visit.vitals();
    if current.hp > 0 {
        return Ok(Vec::new());
    }
    visit.combat.clear_skill_connection();
    // `Revival@recoveryRateHp`: revival restores a fraction of maximum HP.
    let revived_hp = ((current.max_hp as f64) * tera_assets::constant("revival_hp_rate"))
        .round_ties_even()
        .max(1.0) as i64;
    let (hp, mp, max_hp, max_mp) = (
        revived_hp.min(current.max_hp),
        current.max_mp,
        current.max_hp,
        current.max_mp,
    );
    let restored = Vitals {
        hp,
        mp,
        max_hp,
        max_mp,
    };
    let owner = visit.character().Id;
    with_database(db, move |store| {
        store.save_vitals(owner, hp, mp).map_err(io::Error::other)
    })
    .await?;
    let mut frames = visit.apply_vitals(restored)?;
    let (_, [x, y, z]) = visit.location();
    let life = S_CREATURE_LIFE {
        GameId: visit.game_id(),
        X: x,
        Y: y,
        Z: z,
        Alive: true,
        ..Default::default()
    }
    .encode()?;
    visit.broadcast_space_except(&life);
    frames.push(life);
    frames.push(visit.build_stat_update().encode()?);
    Ok(frames)
}

async fn handle_loot(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    npcs: WorldNpcs,
    visit: &mut Visit,
    packet: &[u8],
) -> io::Result<Vec<Vec<u8>>> {
    if visit.vitals().hp <= 0 {
        return Ok(Vec::new());
    }
    let req = C_TRY_LOOT_DROPITEM::decode(packet)?;
    let space = visit.world_space();
    let (_, xyz) = visit.location();
    let owner = visit.character().Id;
    let Some(drop) = npcs
        .lock()
        .unwrap()
        .claim_drop(space, req.GameId, owner, xyz)
    else {
        return Ok(Vec::new());
    };
    let amount = u32::try_from(drop.amount).unwrap_or(0);
    let item_id = drop.item_id;
    let Some(balance) = with_database(db.clone(), move |store| {
        store
            .grant_loot(owner, item_id, amount, GOLD_ITEM_ID)
            .map_err(io::Error::other)
    })
    .await?
    else {
        return Ok(Vec::new());
    };
    let loot_pkt = S_LOOT_DROPITEM {
        DropId: drop.game_id,
        LooterId: visit.game_id(),
        OwnerId: drop.owner_game_id,
        Success: true,
    }
    .encode()?;
    let despawn_pkt = S_DESPAWN_DROPITEM {
        GameId: drop.game_id,
    }
    .encode()?;
    visit.broadcast_space_except(&loot_pkt);
    visit.broadcast_space_except(&despawn_pkt);
    let mut frames = vec![loot_pkt, despawn_pkt];
    if item_id == GOLD_ITEM_ID {
        frames.extend(system_chat(&format!(
            "Looted {} gold (Total: {balance}).",
            drop.amount
        ))?);
    } else {
        frames.extend(system_chat(&format!(
            "Looted item #{item_id} x{}.",
            drop.amount
        ))?);
    }
    frames.extend(inventory::initial(db, catalog, visit).await?);
    Ok(frames)
}

fn connected_cast(catalog: &RuntimeCatalog, visit: &Visit, requested: u32) -> Option<(u32, u32)> {
    let template = visit.template_id();
    let now = tokio::time::Instant::now();
    let previous = visit
        .combat
        .last_cast
        .as_ref()
        .filter(|cast| cast.expires_at > now);
    let previous_skill =
        previous.and_then(|cast| catalog.combat.player_skill(template, cast.skill_id));
    let button = catalog
        .combat
        .change_skill_button(template, requested)
        .unwrap_or(requested);
    let Some(button_skill) = catalog.combat.player_skill(template, button) else {
        return Some((requested, button));
    };
    let matches = |rule: &tera_datacenter::SkillConnection| {
        let excluded = previous_skill.is_some_and(|prior| {
            rule.excluded_categories
                .iter()
                .any(|category| prior.categories.contains(category))
        });
        !excluded
            && if let Some(abnormality) = rule.required_abnormality {
                visit.can_inspect_abnormality(visit.game_id(), abnormality)
            } else {
                !rule.required_categories.is_empty()
                    && previous_skill.is_some_and(|prior| {
                        rule.required_categories
                            .iter()
                            .all(|category| prior.categories.contains(category))
                    })
            }
    };
    let candidates = |skill: &tera_datacenter::PlayerSkill| {
        skill
            .connections
            .iter()
            .filter(|rule| matches(rule))
            .filter_map(|rule| catalog.combat.player_skill(template, rule.skill_id))
            .collect::<Vec<_>>()
    };
    let mut matched = None;
    for skill in candidates(button_skill) {
        if skill.is_connect
            && skill
                .connections
                .iter()
                .any(|rule| !rule.required_categories.is_empty())
        {
            if let Some(action) = candidates(skill).first().copied() {
                matched = Some(action);
                break;
            }
        } else if matched.is_none() {
            matched = Some(skill);
        }
    }
    if let Some(action) = matched {
        if button_skill.is_connect
            && previous.is_some_and(|cast| cast.button_id == button && cast.ready_at > now)
        {
            return None;
        }
        return Some((action.skill_id, button));
    }
    if let Some(prior) = previous
        && let Some(previous_skill) = previous_skill
        && catalog
            .combat
            .player_skill(template, prior.button_id)
            .is_some_and(|skill| skill.is_connect)
    {
        let next = previous_skill.connect_next_skill_id;
        if next != 0
            && (button == prior.button_id || requested == next)
            && catalog.combat.player_skill(template, next).is_some()
        {
            return (prior.ready_at <= now).then_some((next, prior.button_id));
        }
    }
    if button_skill.redirect_skill_id != 0
        && button_skill.stage_durations_ms.is_empty()
        && catalog
            .combat
            .player_skill(template, button_skill.redirect_skill_id)
            .is_some()
    {
        return Some((button_skill.redirect_skill_id, button));
    }
    Some((requested, button))
}

async fn play_skill(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    npcs: WorldNpcs,
    visit: &mut Visit,
    mut cast: SkillCast,
) -> io::Result<Vec<Vec<u8>>> {
    let vitals = visit.vitals();
    if vitals.hp <= 0 {
        return Ok(Vec::new());
    }
    let mut frames = Vec::new();
    if visit.mount_id != 0 {
        frames.extend(visit.set_mount(0, 0)?);
    }
    let template_id = visit.template_id();
    let requested_skill_id = cast.skill_id;
    let requested_template_skill = (cast.skill_id & SKILL_TEMPLATE_MASK) as u32;
    let Some((player_skill_id, button_id)) =
        connected_cast(&catalog, visit, requested_template_skill)
    else {
        return Ok(vec![
            S_CANNOT_START_SKILL {
                SkillId: requested_skill_id,
            }
            .encode()?,
        ]);
    };
    let skill_info = catalog
        .combat
        .player_skill(template_id, player_skill_id)
        .cloned();
    if player_skill_id != requested_template_skill {
        cast.skill_id = encode_action_skill_id(player_skill_id);
        cast.held_input &= skill_info
            .as_ref()
            .is_some_and(|skill| skill.is_held || skill.hit_on_release);
    }
    // Non-damaging evasive movement (rolls, dashes) does not enter the combat stance.
    let evasive = skill_info.as_ref().is_some_and(|skill| {
        skill.is_non_damaging && (skill.stamina_cost.is_some() || skill.moves_caster)
    });
    // The requested skill keeps its own cooldown when it was redirected.
    let cooldown_info = catalog
        .combat
        .skill_cooldown(template_id, requested_template_skill)
        .filter(|info| {
            requested_template_skill == player_skill_id
                || info.cooldown_ms > 0
                || info.show_cooldown_ms > 0
                || info.cooldown_group > 0
        })
        .or_else(|| catalog.combat.skill_cooldown(template_id, player_skill_id))
        .cloned();

    let mp_cost = skill_info.as_ref().map_or(0, |s| {
        s.mp_cost
            .saturating_add(visit.crest_skill_modifiers(&s.categories).1)
            .max(0)
    });
    let stamina_cost = skill_info
        .as_ref()
        .and_then(|skill| skill.stamina_cost)
        .unwrap_or(0)
        .max(0);
    let (stamina, stamina_max) = visit.stamina();
    if mp_cost > vitals.mp || (stamina_cost > 0 && (stamina_max == 0 || stamina_cost > stamina)) {
        return Ok(vec![
            S_CANNOT_START_SKILL {
                SkillId: encode_action_skill_id(player_skill_id),
            }
            .encode()?,
        ]);
    }

    let now = Instant::now();
    if let Some(info) = cooldown_info.as_ref().filter(|_| !visit.combat.no_cooldown) {
        if info.cooldown_group > 0
            && visit
                .combat
                .shared_cooldowns
                .get(&info.cooldown_group)
                .is_some_and(|&until| until > now)
        {
            return Ok(vec![
                S_CANNOT_START_SKILL {
                    SkillId: encode_action_skill_id(player_skill_id),
                }
                .encode()?,
            ]);
        }
        // Without its own `coolTime`, a skill uses the cooldown the client shows for it.
        let base_cooldown_ms = if info.cooldown_ms > 0 {
            info.cooldown_ms
        } else {
            info.show_cooldown_ms
        };
        if base_cooldown_ms > 0 {
            let cooldown_ms = (f64::from(base_cooldown_ms)
                * visit.crest_skill_modifiers(&info.categories).0)
                .round_ties_even()
                .max(1.0) as i32;
            let queue = visit
                .combat
                .skill_cooldowns
                .entry(info.skill_id)
                .or_default();
            while queue.front().is_some_and(|&ready| ready <= now) {
                queue.pop_front();
            }
            let max_stacks = info.max_stacks.max(1) as usize;
            if queue.len() >= max_stacks {
                return Ok(vec![
                    S_CANNOT_START_SKILL {
                        SkillId: encode_action_skill_id(player_skill_id),
                    }
                    .encode()?,
                ]);
            }
            let start = queue.back().copied().unwrap_or(now);
            let cd = Duration::from_millis(cooldown_ms as u64);
            queue.push_back(start + cd);
            let remaining = queue.front().map_or(0, |&ready| {
                ready.saturating_duration_since(now).as_millis() as i32
            });
            let uses_stacks = max_stacks > 1;
            frames.push(
                S_START_COOLTIME_SKILL {
                    SkillId: encode_action_skill_id(info.skill_id),
                    Milliseconds: if uses_stacks { cooldown_ms } else { remaining },
                    UsedStacks: if uses_stacks { queue.len() as u32 } else { 0 },
                    NextStackMilliseconds: if uses_stacks { remaining } else { 0 },
                }
                .encode()?,
            );
        }
        if info.cooldown_group > 0 && info.shared_cooldown_ms > 0 {
            visit.combat.shared_cooldowns.insert(
                info.cooldown_group,
                now + Duration::from_millis(info.shared_cooldown_ms as u64),
            );
        }
    }

    if mp_cost > 0 {
        let updated = Vitals {
            mp: (vitals.mp - mp_cost).max(0),
            ..vitals
        };
        frames.extend(visit.apply_vitals(updated)?);
    }
    if stamina_cost > 0 {
        let remaining = stamina - stamina_cost;
        visit.combat.stamina = Some(remaining);
        if visit.combat.stamina_due.is_none()
            && let Some(pool) = visit.class_resource()
            && pool.recovery_per_tick() > 0
        {
            visit.combat.stamina_due =
                Some(tokio::time::Instant::now() + Duration::from_millis(pool.tick_ms.max(1)));
        }
        frames.push(stamina_frame(remaining, stamina_max)?);
    }

    let (_, current_xyz) = visit.location();
    let (xyz, heading, dest) = if is_valid_coord(cast.xyz)
        && is_valid_coord(cast.dest)
        && dist_sq(cast.xyz, current_xyz) <= 1500.0 * 1500.0
    {
        (cast.xyz, cast.heading, cast.dest)
    } else {
        (current_xyz, visit.heading(), current_xyz)
    };
    if let Some(previous) = visit.combat.active_skill.take() {
        let (_, [px, py, pz]) = visit.location();
        let cancel_prev = S_ACTION_END {
            GameId: visit.game_id(),
            X: px,
            Y: py,
            Z: pz,
            Heading: visit.heading(),
            TemplateId: template_id,
            SkillId: previous.skill_id,
            Type: 4,
            ActionId: previous.action_id,
        }
        .encode()?;
        visit.broadcast_space_except(&cancel_prev);
        frames.push(cancel_prev);
    }

    visit.set_action_position(xyz, heading);

    // Skills without attack power that only affect their caster (self buffs) keep the stance.
    let self_buff_only = skill_info.as_ref().is_some_and(|s| {
        !s.self_abnormalities.is_empty() && (s.is_non_damaging || s.total_atk <= 0.0)
    });
    if !self_buff_only && !evasive {
        visit.combat.last_combat_at = Some(tokio::time::Instant::now());
    }
    if !self_buff_only && !evasive && !visit.combat.in_combat {
        visit.combat.in_combat = true;
        let stance = S_USER_STATUS {
            GameId: visit.game_id(),
            Status: 1,
            BySkill: true,
        }
        .encode()?;
        visit.broadcast_space_except(&stance);
        frames.push(stance);
        if visit.combat_speed_bonus() != 0 {
            frames.push(visit.build_stat_update().encode()?);
        }
    }

    let record_fallback = |reason| {
        visit.fallback_usage.record(Fallback::PlayerSkill {
            template_id,
            skill_id: player_skill_id,
            reason,
        });
    };
    match &skill_info {
        None => record_fallback(PlayerReason::MissingDefinition),
        Some(info) if info.stage_durations_ms.is_empty() => {
            record_fallback(PlayerReason::MissingStageDurations)
        }
        _ => {}
    }
    let invincible_ms = skill_info.as_ref().map_or(0, |s| s.invincible_ms.max(0));
    let stage_durations = skill_info
        .as_ref()
        .filter(|s| !s.stage_durations_ms.is_empty())
        .map_or_else(
            || vec![invincible_ms.max(700)],
            |s| s.stage_durations_ms.clone(),
        );
    let stage_anim_seqs = skill_info
        .as_ref()
        .map_or_else(Vec::new, |s| s.stage_anim_seqs.clone());
    let moves_caster = skill_info.as_ref().is_some_and(|s| s.moves_caster);
    let mut root_motion_distance = skill_info.as_ref().map_or(0.0, |s| s.root_motion_distance);
    if moves_caster && root_motion_distance.abs() < 10.0 {
        record_fallback(PlayerReason::EstimatedEvadeDistance);
        let evade_dist = skill_info
            .as_ref()
            .filter(|s| s.attack_range > 0.0)
            .map_or(250.0, |s| s.attack_range.clamp(150.0, 300.0));
        let is_backward_evade = matches!(player_skill_id, 70100 | 60100 | 260100);
        root_motion_distance = if is_backward_evade {
            -evade_dist
        } else {
            evade_dist
        };
    }

    visit.combat.next_action_id = visit.combat.next_action_id.wrapping_add(1).max(1);
    let action_id = visit.combat.next_action_id;
    let first_delay = if cast.held_input {
        8_000
    } else {
        stage_delay_ms(&stage_durations, 0, invincible_ms)
    };
    let stage = S_ACTION_STAGE {
        AnimSeq: to_wire_anim_seq(&stage_anim_seqs, 0),
        GameId: visit.game_id(),
        X: xyz[0],
        Y: xyz[1],
        Z: xyz[2],
        Heading: heading,
        TemplateId: template_id,
        SkillId: cast.skill_id,
        Stage: 0,
        Speed: 1.0,
        ProjectileSpeed: 1.0,
        ActionId: action_id,
        EffectScale: 1.0,
        Moving: cast.moving,
        DestX: dest[0],
        DestY: dest[1],
        DestZ: dest[2],
        Target: cast.target,
    }
    .encode()?;
    let now_stage = tokio::time::Instant::now();
    let connection_effect = skill_info
        .as_ref()
        .and_then(|skill| skill.connection_effect)
        .and_then(|effect| {
            catalog
                .abnormality_duration(effect.abnormality_id)
                .map(|duration| (effect, duration))
        });
    let action_length: u64 = stage_durations
        .iter()
        .map(|&duration| duration.max(0) as u64)
        .sum();
    visit.combat.last_cast = skill_info.as_ref().map(|skill| LastCast {
        button_id,
        skill_id: player_skill_id,
        ready_at: now_stage
            + Duration::from_millis(u64::from(skill.rear_cancel_ms.saturating_sub(30))),
        // Category connections need the previous skill to still be playing: once its action
        // ends, the button starts the chain from its first hit again. Abnormality connections
        // check the abnormality itself, so the connection effect does not extend this window.
        expires_at: now_stage + Duration::from_millis(action_length),
    });
    visit.combat.active_skill = Some(ActiveSkill {
        action_id,
        skill_id: cast.skill_id,
        requested_skill_id,
        origin: xyz,
        stage: 0,
        started_at: now_stage,
        next_stage_at: now_stage + Duration::from_millis(first_delay),
        stage_durations_ms: stage_durations,
        invincible_ms,
        moving: cast.moving,
        moves_caster,
        root_motion_distance,
        stage_anim_seqs,
        dest,
        target: cast.target,
        pressed: cast.held_input,
        hit_targets: HashSet::new(),
    });
    for buff in skill_info
        .as_ref()
        .map_or(&[][..], |s| s.self_abnormalities.as_slice())
    {
        visit.combat.pending_self_buffs.push((
            action_id,
            buff.abnormality_id,
            now_stage + Duration::from_millis(u64::from(buff.delay_ms)),
        ));
    }
    visit.broadcast_space_except(&stage);
    frames.push(stage);
    if let Some((effect, duration)) = connection_effect {
        if effect.delay_ms == 0 {
            frames.extend(visit.apply_abnormality(effect.abnormality_id, duration)?);
        } else {
            visit.combat.pending_self_buffs.push((
                action_id,
                effect.abnormality_id,
                now_stage + Duration::from_millis(u64::from(effect.delay_ms)),
            ));
        }
    }

    // Held press inputs (block stances like Axe Block 20100 and charge-ups like Thunder Strike 30100)
    // never deal damage on press; charge skills resolve when released.
    let non_damaging =
        self_buff_only || cast.held_input || skill_info.as_ref().is_some_and(|s| s.is_non_damaging);
    if !non_damaging {
        let range = skill_info.as_ref().map_or(240.0, |s| {
            if s.attack_range > 0.0 {
                s.attack_range
            } else {
                visit.fallback_usage.record(Fallback::PlayerSkill {
                    template_id,
                    skill_id: player_skill_id,
                    reason: PlayerReason::MissingAttackRange,
                });
                240.0
            }
        });
        let angle = skill_info.as_ref().map_or(180.0, |s| s.attack_angle);
        let skill_factor = skill_info.as_ref().map_or(1.0, |s| {
            s.physical_factor.max(s.magical_factor).clamp(0.5, 4.0)
        });
        let base_mult = skill_info.as_ref().map_or(1.0, |s| {
            if s.damage_multiplier > 0.0 {
                s.damage_multiplier
            } else {
                1.0
            }
        }) * skill_factor;
        // Each impact hits its own area. The widest area of an impact sets its reach, so a
        // t=0 contact area (radius 1 on every Brawler punch) only touches targets in contact
        // instead of everything in the skill's range at the start of the animation.
        let mut impacts: Vec<(i32, f32, f64, f32, f32)> = match skill_info.as_ref() {
            Some(s) if !s.impacts.is_empty() => s
                .impacts
                .iter()
                .map(|i| {
                    let m = if i.damage_multiplier > 0.0 {
                        i.damage_multiplier
                    } else {
                        1.0
                    };
                    let (reach, arc) = i
                        .areas
                        .iter()
                        .filter(|area| area.radius > 0.0)
                        .max_by(|a, b| a.radius.total_cmp(&b.radius))
                        .map_or((range, angle), |area| (area.radius, area.angle));
                    (i.delay_ms.max(0), m, i.power, reach, arc)
                })
                .collect(),
            Some(s) => vec![(s.hit_delay_ms.max(0), 1.0, 0.0, range, angle)],
            None => vec![(0, 1.0, 0.0, range, angle)],
        };
        // The reference server deals no damage from areas without power, such as the t=0
        // lock-on entries. Without authored power, skip t=0 entries when delayed impacts exist.
        if impacts.iter().any(|&(_, _, power, _, _)| power > 0.0) {
            impacts.retain(|&(_, _, power, _, _)| power > 0.0);
        } else if impacts.iter().any(|&(d, _, _, _, _)| d > 0) {
            impacts.retain(|&(d, _, _, _, _)| d > 0);
        }
        let now_tokio = tokio::time::Instant::now();
        let hit_targets = if cast.targets.is_empty() {
            vec![cast.target]
        } else {
            cast.targets.clone()
        };
        let impact_hits: Vec<_> = impacts
            .into_iter()
            .flat_map(|impact| hit_targets.iter().map(move |&target| (impact, target)))
            .collect();
        for ((delay_ms, impact_mult, power, range, angle), target) in impact_hits {
            let spec = HitSpec::new(skill_info.as_ref(), power, base_mult * impact_mult);
            if delay_ms > 0 {
                visit.combat.pending_hits.push(PendingHit {
                    due_at: now_tokio + Duration::from_millis(delay_ms as u64),
                    action_id,
                    skill_id: cast.skill_id,
                    range,
                    angle,
                    spec,
                    target,
                });
            } else {
                frames.extend(
                    resolve_skill_hits(
                        db.clone(),
                        catalog.clone(),
                        npcs.clone(),
                        visit,
                        Some(action_id),
                        cast.skill_id,
                        xyz,
                        heading,
                        range,
                        angle,
                        spec,
                        target,
                        None,
                    )
                    .await?,
                );
            }
        }
    }

    Ok(frames)
}

#[allow(clippy::too_many_arguments)]
async fn resolve_skill_hits(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    npcs: WorldNpcs,
    visit: &mut Visit,
    action_id: Option<u32>,
    skill_id: u64,
    xyz: [f32; 3],
    heading: i16,
    range: f32,
    angle: f32,
    spec: HitSpec,
    explicit_target: u64,
    timing: Option<(
        &crate::timing::Trace,
        std::time::Instant,
        std::time::Instant,
    )>,
) -> io::Result<Vec<Vec<u8>>> {
    let mut frames = Vec::new();
    let mut kills = Vec::new();
    let space = visit.world_space();
    let char_id = visit.character().Id;
    let template_id = visit.template_id();
    let level = i64::from(visit.character().Level.max(1));
    let targets = npcs.lock().unwrap().find_targets(
        space,
        &visit.visible_npcs,
        xyz,
        heading,
        range,
        angle,
        explicit_target,
        visit.combat.fired_locks.contains(&explicit_target),
    );
    for target_id in targets {
        if let Some(aid) = action_id
            && let Some(active) = visit.combat.active_skill.as_mut()
            && active.action_id == aid
            && !active.hit_targets.insert(target_id)
        {
            continue;
        }
        visit.combat.next_hit_id = visit.combat.next_hit_id.wrapping_add(1).max(1);
        let hit_id = visit.combat.next_hit_id;
        let stats = visit.combat_stats();
        let defender = (spec.power > 0.0)
            .then(|| npcs.lock().unwrap().defender(space, target_id, xyz))
            .flatten();
        let (damage, is_crit) = if let Some((defender, direction)) = defender {
            let attacker = crate::damage::Attacker::player(
                visit.character().Class,
                level as i32,
                stats.gear.min_atk,
                stats.gear.max_atk,
                stats.power_bonus,
            );
            let hit = crate::damage::Hit {
                power: spec.power,
                physical_factor: f64::from(spec.physical_factor),
                magical_factor: f64::from(spec.magical_factor),
                damage_type: spec.damage_type,
                ignore_defence_rate: 0.0,
                critical_rate: 1.0,
                direction,
            };
            let seed = (u64::from(hit_id) << 32) ^ u64::from(char_id as u32) ^ skill_id;
            let outcome = crate::damage::resolve(
                &attacker,
                &defender,
                &hit,
                &mut crate::damage::SplitMix(seed),
            );
            (outcome.amount, outcome.critical)
        } else {
            visit.fallback_usage.record(Fallback::PlayerSkill {
                template_id,
                skill_id: (skill_id & SKILL_TEMPLATE_MASK) as u32,
                reason: PlayerReason::EstimatedDamage,
            });
            // Deterministic-spread crit & variance roll seeded by hit_id.
            let roll = hit_id.wrapping_mul(2_654_435_761) % 10_000;
            let is_crit = roll < spec.legacy_crit_bp;
            let variance = i64::from(hit_id.wrapping_mul(224_682_251) % (80 + level as u32 * 15));
            (
                stats.outgoing_damage(level as i32, variance, spec.legacy_multiplier, is_crit),
                is_crit,
            )
        };
        let (outcome, applied) = {
            let mut registry = npcs.lock().unwrap();
            let Some(outcome) = registry.apply_damage(space, target_id, char_id, damage) else {
                continue;
            };
            (outcome, timing.map(|_| std::time::Instant::now()))
        };
        if let Some(((trace, due, dispatch), applied)) = timing.zip(applied) {
            trace.record(crate::timing::Sample {
                event: "player_hit",
                space: Some(space),
                due,
                dispatch,
                applied,
            });
        }
        let hit_pkt = S_EACH_SKILL_RESULT {
            Source: visit.game_id(),
            Target: outcome.npc_id,
            TemplateId: template_id,
            SkillId: skill_id,
            OriginSkill: skill_id,
            Id: hit_id,
            Value: outcome.applied_damage,
            Type: 1,
            Crit: is_crit,
            ..Default::default()
        }
        .encode()?;
        let hp_pkt = S_CREATURE_CHANGE_HP {
            CurHp: outcome.hp,
            MaxHp: outcome.max_hp,
            Diff: -outcome.applied_damage,
            Type: 0,
            Target: outcome.npc_id,
            Source: visit.game_id(),
            Crit: is_crit,
            ..Default::default()
        }
        .encode()?;
        let status = if outcome.killed {
            NpcStatus::Dead
        } else if outcome.aggro_target_game_id != 0 {
            NpcStatus::Combat
        } else {
            NpcStatus::Peace
        };
        let status_pkt = status.encode(
            outcome.npc_id,
            compute_hp_level(outcome.hp, outcome.max_hp),
            outcome.aggro_target_game_id,
        )?;
        let show_hp_pkt = S_SHOW_HP {
            GameId: outcome.npc_id,
            CurHp: outcome.hp,
            MaxHp: outcome.max_hp,
            Enemy: !outcome.template.is_villager,
            ..Default::default()
        }
        .encode()?;
        visit.broadcast_npc_viewers(outcome.npc_id, &hit_pkt);
        visit.broadcast_npc_viewers(outcome.npc_id, &hp_pkt);
        visit.broadcast_npc_viewers(outcome.npc_id, &status_pkt);
        frames.push(hit_pkt);
        frames.push(hp_pkt);
        frames.push(status_pkt);
        frames.push(show_hp_pkt);
        if outcome.template.is_boss || visit.combat.boss_gauges.contains(&outcome.npc_id) {
            let boss_pkt = S_BOSS_GAGE_INFO {
                GameId: outcome.npc_id,
                HuntingZoneId: u32::from(outcome.template.key.hunting_zone_id),
                TemplateId: outcome.template.key.template_id,
                Target: visit.game_id(),
                // The historical server passes the HP change here and always sets the final byte.
                Unk1: i32::try_from(-outcome.applied_damage).unwrap_or(i32::MIN),
                CurHp: outcome.hp,
                MaxHp: outcome.max_hp,
                Unk3: 1,
                ..Default::default()
            }
            .encode()?;
            visit.broadcast_npc_viewers(outcome.npc_id, &boss_pkt);
            frames.push(boss_pkt);
            if let Some(frame) = boss_gauge_stack(
                outcome.npc_id,
                outcome.template.key,
                outcome.hp,
                outcome.max_hp,
            )? {
                visit.broadcast_npc_viewers(outcome.npc_id, &frame);
                frames.push(frame);
            }
        }
        if outcome.newly_aggroed {
            frames.push(
                S_NPC_TARGET_USER {
                    Target: outcome.npc_id,
                    Status: 1,
                }
                .encode()?,
            );
        }
        if outcome.killed {
            let despawn = S_DESPAWN_NPC {
                GameId: outcome.npc_id,
                X: outcome.xyz[0],
                Y: outcome.xyz[1],
                Z: outcome.xyz[2],
                Type: 5,
                ..Default::default()
            }
            .encode()?;
            visit.broadcast_npc_viewers(outcome.npc_id, &despawn);
            frames.push(despawn);
            kills.push(outcome);
        }
    }
    for kill in kills {
        frames.extend(
            on_monster_killed(
                db.clone(),
                catalog.clone(),
                npcs.clone(),
                visit,
                kill.npc_id,
                kill.xyz,
                &kill.template,
            )
            .await?,
        );
    }
    Ok(frames)
}

/// The GF boss gauge shows its HP bar count (`X10`) through the stack marker, since the client
/// no longer carries the historical `BossGage@layer`. The stack is the number of bars left.
fn boss_gauge_stack(
    game_id: u64,
    key: QuestNpc,
    hp: i64,
    max_hp: i64,
) -> io::Result<Option<Vec<u8>>> {
    let Some(layers) = tera_assets::boss_gauge_layers(key.hunting_zone_id, key.template_id) else {
        return Ok(None);
    };
    let stack = if hp <= 0 || max_hp <= 0 {
        0
    } else {
        let layers = i64::from(layers);
        ((hp.min(max_hp) * layers + max_hp - 1) / max_hp).clamp(1, layers) as i32
    };
    S_BOSS_GAGE_STACK_INFO {
        GameId: game_id,
        HuntingZoneId: u32::from(key.hunting_zone_id),
        TemplateId: key.template_id,
        Stack: stack,
        ..Default::default()
    }
    .encode()
    .map(Some)
}

async fn on_monster_killed(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    npcs: WorldNpcs,
    visit: &mut Visit,
    npc_id: u64,
    xyz: [f32; 3],
    template: &tera_datacenter::NpcTemplate,
) -> io::Result<Vec<Vec<u8>>> {
    let mut frames = Vec::new();
    let owner = visit.character().Id;
    let class = visit.character().Class;
    let previous_level = visit.character().Level;
    let gained_exp = npc_key_exp(template);

    // 1. Award XP & persist progression.
    let progression = with_database(db.clone(), move |store| {
        let current = store
            .progression(owner)
            .map_err(io::Error::other)?
            .ok_or_else(|| {
                io::Error::new(io::ErrorKind::NotFound, "character progression missing")
            })?;
        let next = crate::progression::calculate_progression(current, gained_exp, 0, class);
        store
            .save_progression(owner, next)
            .map_err(io::Error::other)?;
        Ok(next)
    })
    .await?;
    frames.extend(visit.apply_progression(progression, gained_exp)?);
    if visit.character().Level > previous_level {
        frames.extend(journal::skills(db.clone(), catalog.clone(), visit).await?);
    }

    // 2. Credit active kill quests.
    let quest_npc = npc_quest_key(template);
    frames.extend(credit_kill_objectives(db.clone(), catalog.clone(), visit, quest_npc).await?);
    if catalog
        .encounter_stages(visit.location().0)
        .next()
        .is_some()
    {
        frames.extend(
            dialog::sync_world_npcs(db.clone(), catalog.clone(), npcs.clone(), visit).await?,
        );
    }

    // 3. Spawn loot drops.
    let space = visit.world_space();
    let killer_name = visit.character().Name.clone();
    let drop_frames =
        npcs.lock()
            .unwrap()
            .spawn_loot(space, npc_id, xyz, owner, &killer_name, template)?;
    for drop_frame in drop_frames {
        visit.broadcast_space_except(&drop_frame);
        frames.push(drop_frame);
    }

    Ok(frames)
}

async fn credit_kill_objectives(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
    killed: QuestNpc,
) -> io::Result<Vec<Vec<u8>>> {
    crate::quests::credit_objectives(db, catalog, visit, move |quest_id, task| {
        // Hunt kills grant their quest item with the monster's chance. The GF DataCenter strips
        // `수여확률`; the curated table restores it.
        task.kill_credits(killed)
            .into_iter()
            .filter(|&(index, _)| {
                let percent =
                    task.kill_credit_percent(index, killed)
                        .min(tera_assets::hunt_credit_percent(
                            quest_id,
                            task.id,
                            index,
                            killed.hunting_zone_id,
                            killed.template_id,
                        ));
                percent >= 100 || getrandom::u32().map_or(true, |roll| roll % 100 < percent)
            })
            .collect()
    })
    .await
}

fn dist_sq(a: [f32; 3], b: [f32; 3]) -> f32 {
    let dx = a[0] - b[0];
    let dy = a[1] - b[1];
    let dz = a[2] - b[2];
    dx * dx + dy * dy + dz * dz
}

#[cfg(test)]
mod boss_gauge_tests {
    use super::*;

    #[test]
    fn boss_gauge_stack_counts_remaining_hp_bars() {
        let predator = QuestNpc {
            hunting_zone_id: 828,
            template_id: 5000,
        };
        let stack = |hp| {
            S_BOSS_GAGE_STACK_INFO::decode(
                &boss_gauge_stack(7, predator, hp, 1000).unwrap().unwrap(),
            )
            .unwrap()
            .Stack
        };
        assert_eq!([1000, 901, 900, 899, 1, 0].map(stack), [10, 10, 9, 9, 1, 0]);
        let ordinary = QuestNpc {
            hunting_zone_id: 828,
            template_id: 5011,
        };
        assert!(boss_gauge_stack(7, ordinary, 10, 10).unwrap().is_none());
    }
}
