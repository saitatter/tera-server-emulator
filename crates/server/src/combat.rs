// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    collections::{HashMap, VecDeque},
    io,
    sync::Arc,
    time::{Duration, Instant},
};

use tera_database::{CharacterProgression, QuestEffects, QuestItemChange};
use tera_datacenter::{JournalTask, QuestNpc, RuntimeCatalog};
use tera_protocol::{
    opcode,
    packets::*,
    wire::{Packet, Record},
};

use crate::{
    dialog, inventory, journal,
    lobby::{Database, with_database},
    npcs::{GOLD_ITEM_ID, WorldNpcs, npc_key_exp, npc_quest_key},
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
    in_combat: bool,
    next_action_id: u32,
    next_hit_id: u32,
}

#[derive(Clone, Copy)]
struct ActiveSkill {
    action_id: u32,
    skill_id: u64,
    origin: [f32; 3],
    stage: u32,
}

struct SkillCast {
    skill_id: u64,
    xyz: [f32; 3],
    heading: i16,
    moving: bool,
    dest: [f32; 3],
    target: u64,
}

fn encode_action_skill_id(skill_id: u32) -> u64 {
    (1u64 << 28) | u64::from(skill_id & SKILL_TEMPLATE_MASK as u32)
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
        opcode::C_TRY_LOOT_DROPITEM => handle_loot(db, catalog, npcs, visit, packet).await,
        opcode::C_REVIVE_NOW => handle_revive(db, visit, packet).await,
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
                },
            )
            .await
        }
        opcode::C_START_TARGETED_SKILL => {
            let req = C_START_TARGETED_SKILL::decode(packet)?;
            let target = req.Targets.first().map_or(0, |t| t.GameId);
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
                return Ok(Vec::new());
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
                },
            )
            .await
        }
        _ => Ok(Vec::new()),
    }
}

fn handle_cancel_skill(visit: &mut Visit, packet: &[u8]) -> io::Result<Vec<Vec<u8>>> {
    if packet.len() != 24 {
        return Ok(Vec::new());
    }
    let req = C_CANCEL_SKILL::decode(packet)?;
    let Some(active) = visit.combat.active_skill else {
        return Ok(Vec::new());
    };
    if active.skill_id != req.SkillId {
        return Ok(Vec::new());
    }
    visit.combat.active_skill = None;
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
    let Some(active) = visit.combat.active_skill else {
        return Ok(Vec::new());
    };
    let expected = active.skill_id & SKILL_TEMPLATE_MASK;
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
    if stage != active.stage {
        return Ok(Vec::new());
    }
    let x = f32::read(packet, &mut cursor)?;
    let y = f32::read(packet, &mut cursor)?;
    let z = f32::read(packet, &mut cursor)?;
    let heading = i16::read(packet, &mut cursor)?;
    let dx = x - active.origin[0];
    let dy = y - active.origin[1];
    let dz = z - active.origin[2];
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
    let (hp, mp, max_hp, max_mp) = (
        current.max_hp,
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
        Res: true,
    }
    .encode()?;
    visit.broadcast_space_except(&life);
    frames.push(life);
    frames.push(
        S_PLAYER_STAT_UPDATE {
            Hp: hp,
            Mp: mp,
            MaxHp: max_hp,
            MaxMp: max_mp,
            Level: visit.character().Level as u16,
            ..Default::default()
        }
        .encode()?,
    );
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

async fn play_skill(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    npcs: WorldNpcs,
    visit: &mut Visit,
    cast: SkillCast,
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
    let player_skill_id = (cast.skill_id & SKILL_TEMPLATE_MASK) as u32;
    let skill_info = catalog
        .combat
        .player_skill(template_id, player_skill_id)
        .cloned();

    let mp_cost = skill_info.as_ref().map_or(0, |s| s.mp_cost.max(0));
    if mp_cost > vitals.mp {
        return Ok(vec![
            S_CANNOT_START_SKILL {
                SkillId: encode_action_skill_id(player_skill_id),
            }
            .encode()?,
        ]);
    }

    let now = Instant::now();
    if let Some(info) = &skill_info {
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
        if info.cooldown_ms > 0 {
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
            let cd = Duration::from_millis(info.cooldown_ms as u64);
            queue.push_back(start + cd);
            let remaining = queue.front().map_or(0, |&ready| {
                ready.saturating_duration_since(now).as_millis() as i32
            });
            let uses_stacks = max_stacks > 1;
            frames.push(
                S_START_COOLTIME_SKILL {
                    SkillId: encode_action_skill_id(info.skill_id),
                    Milliseconds: if uses_stacks {
                        info.cooldown_ms
                    } else {
                        remaining
                    },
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

    let (_, current_xyz) = visit.location();
    let (xyz, heading, dest) = if is_valid_coord(cast.xyz)
        && is_valid_coord(cast.dest)
        && dist_sq(cast.xyz, current_xyz) <= 1500.0 * 1500.0
    {
        (cast.xyz, cast.heading, cast.dest)
    } else {
        (current_xyz, visit.heading(), current_xyz)
    };
    visit.set_action_position(xyz, heading);

    if !visit.combat.in_combat {
        visit.combat.in_combat = true;
        let stance = S_USER_STATUS {
            GameId: visit.game_id(),
            Status: 1,
            BySkill: true,
        }
        .encode()?;
        visit.broadcast_space_except(&stance);
        frames.push(stance);
    }

    visit.combat.next_action_id = visit.combat.next_action_id.wrapping_add(1).max(1);
    let action_id = visit.combat.next_action_id;
    visit.combat.active_skill = Some(ActiveSkill {
        action_id,
        skill_id: cast.skill_id,
        origin: xyz,
        stage: 0,
    });

    let stage = S_ACTION_STAGE {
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
        ..Default::default()
    }
    .encode()?;
    visit.broadcast_space_except(&stage);
    frames.push(stage);

    let non_damaging = skill_info.as_ref().is_some_and(|s| s.is_non_damaging);
    let mut kills = Vec::new();
    if !non_damaging {
        let range = skill_info.as_ref().map_or(240.0, |s| {
            if s.attack_range > 0.0 {
                s.attack_range
            } else {
                240.0
            }
        });
        let angle = skill_info.as_ref().map_or(180.0, |s| s.attack_angle);
        let mult = skill_info.as_ref().map_or(1.0, |s| {
            if s.damage_multiplier > 0.0 {
                s.damage_multiplier
            } else {
                1.0
            }
        });
        let space = visit.world_space();
        let char_id = visit.character().Id;
        let base_damage =
            ((i64::from(visit.character().Level.max(1)) * 45 + 120) as f32 * mult).round() as i64;
        let targets =
            npcs.lock()
                .unwrap()
                .find_targets(space, xyz, heading, range, angle, cast.target);
        for target_id in targets {
            let outcome = npcs
                .lock()
                .unwrap()
                .apply_damage(space, target_id, char_id, base_damage);
            let Some(outcome) = outcome else {
                continue;
            };
            visit.combat.next_hit_id = visit.combat.next_hit_id.wrapping_add(1).max(1);
            let hit_id = visit.combat.next_hit_id;
            let hit_pkt = S_EACH_SKILL_RESULT {
                Source: visit.game_id(),
                Target: outcome.npc_id,
                TemplateId: template_id,
                SkillId: cast.skill_id,
                OriginSkill: cast.skill_id,
                Id: hit_id,
                Value: base_damage,
                Type: 1,
                ..Default::default()
            }
            .encode()?;
            let hp_pkt = S_CREATURE_CHANGE_HP {
                CurHp: outcome.hp,
                MaxHp: outcome.max_hp,
                Diff: -base_damage,
                Type: 0,
                Target: outcome.npc_id,
                Source: visit.game_id(),
                ..Default::default()
            }
            .encode()?;
            visit.broadcast_space_except(&hit_pkt);
            visit.broadcast_space_except(&hp_pkt);
            frames.push(hit_pkt);
            frames.push(hp_pkt);
            if outcome.template.is_boss {
                let boss_pkt = S_BOSS_GAGE_INFO {
                    GameId: outcome.npc_id,
                    HuntingZoneId: u32::from(outcome.template.key.hunting_zone_id),
                    TemplateId: outcome.template.key.template_id,
                    Target: visit.game_id(),
                    CurHp: outcome.hp,
                    MaxHp: outcome.max_hp,
                    ..Default::default()
                }
                .encode()?;
                visit.broadcast_space_except(&boss_pkt);
                frames.push(boss_pkt);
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
                visit.broadcast_space_except(&despawn);
                frames.push(despawn);
                kills.push(outcome);
            }
        }
    }

    visit.combat.active_skill = None;
    let end = S_ACTION_END {
        GameId: visit.game_id(),
        X: xyz[0],
        Y: xyz[1],
        Z: xyz[2],
        Heading: heading,
        TemplateId: template_id,
        SkillId: cast.skill_id,
        Type: 0,
        ActionId: action_id,
    }
    .encode()?;
    visit.broadcast_space_except(&end);
    frames.push(end);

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
        let next = dialog::calculate_progression(current, gained_exp, 0, class);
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
    let owner = visit.character().Id;
    let class = visit.character().Class;
    let rules = catalog.clone();
    let (changed, inventory_changed, gained_exp, progression) =
        with_database(db.clone(), move |store| {
            let rows = store.quest_journal(owner).map_err(io::Error::other)?;
            let mut changed = false;
            let mut inventory_changed = false;
            let mut gained_exp = 0i64;
            let mut progression: Option<CharacterProgression> = None;
            for row in rows
                .into_iter()
                .filter(|row| !row.completed && row.step > 0)
            {
                let Some(quest) = rules.quest(row.id) else {
                    continue;
                };
                let Some(task) = quest.task(row.step) else {
                    continue;
                };
                let credits = task.kill_credits(killed);
                if credits.is_empty() {
                    continue;
                }
                let next_task = task
                    .next_id
                    .and_then(|id| (id > task.id).then(|| quest.task(id)).flatten());
                let step_reward = next_task.and_then(|_| quest.reward(task.reward_group));
                let mut items = task_item_changes(task);
                if let Some(reward) = step_reward {
                    items.extend(
                        reward
                            .items
                            .iter()
                            .filter(|item| {
                                item.character_class
                                    .is_none_or(|required| required == class)
                            })
                            .filter_map(|item| {
                                Some(QuestItemChange {
                                    item: item.item_id,
                                    amount: i32::try_from(item.amount).ok()?,
                                    restore_missing: false,
                                })
                            }),
                    );
                }
                let (next_step, next_count) = next_task
                    .map(|next| (next.id, next.target_count().unwrap_or(0)))
                    .unwrap_or((0, 0));
                let progression_effect = if let Some(reward) = step_reward
                    && (reward.exp > 0 || reward.money > 0)
                {
                    let current = store
                        .progression(owner)
                        .map_err(io::Error::other)?
                        .ok_or_else(|| {
                            io::Error::new(io::ErrorKind::NotFound, "character progression missing")
                        })?;
                    Some(dialog::calculate_progression(
                        current,
                        reward.exp,
                        reward.money,
                        class,
                    ))
                } else {
                    None
                };
                let transition = tera_database::QuestTransition {
                    next_step,
                    next_target_count: next_count,
                    complete: false,
                    effects: QuestEffects {
                        items,
                        progression: progression_effect,
                        ..Default::default()
                    },
                };
                if let Some(saved) = store
                    .record_objectives(owner, row.id, task.id, &credits, &transition)
                    .map_err(io::Error::other)?
                {
                    changed = true;
                    let advanced = saved.step != task.id;
                    inventory_changed |= advanced && !transition.effects.items.is_empty();
                    if advanced && let Some(reward) = step_reward {
                        gained_exp = gained_exp.saturating_add(reward.exp.max(0));
                        if reward.exp > 0 || reward.money > 0 {
                            progression = store.progression(owner).map_err(io::Error::other)?;
                        }
                    }
                }
            }
            Ok((changed, inventory_changed, gained_exp, progression))
        })
        .await?;

    let mut frames = Vec::new();
    if let Some(progression) = progression {
        frames.extend(visit.apply_progression(progression, gained_exp)?);
    }
    if inventory_changed {
        frames.extend(inventory::initial(db.clone(), catalog.clone(), visit).await?);
    }
    if changed {
        frames.extend(journal::refresh(db.clone(), catalog.clone(), visit).await?);
        frames.extend(dialog::refresh_markers(db, catalog, visit).await?);
    }
    Ok(frames)
}

fn task_item_changes(task: &JournalTask) -> Vec<QuestItemChange> {
    let mut changes = Vec::new();
    for item in &task.consumed_items {
        if item.item_id != 0 && item.amount > 0 {
            changes.push(QuestItemChange {
                item: item.item_id,
                amount: -item.amount,
                restore_missing: false,
            });
        }
    }
    for item in &task.granted_items {
        if item.item_id != 0 && item.amount > 0 {
            changes.push(QuestItemChange {
                item: item.item_id,
                amount: item.amount,
                restore_missing: false,
            });
        }
    }
    for item in &task.restored_items {
        if item.item_id != 0 && item.amount > 0 {
            changes.push(QuestItemChange {
                item: item.item_id,
                amount: item.amount,
                restore_missing: true,
            });
        }
    }
    changes
}

fn dist_sq(a: [f32; 3], b: [f32; 3]) -> f32 {
    let dx = a[0] - b[0];
    let dy = a[1] - b[1];
    let dz = a[2] - b[2];
    dx * dx + dy * dy + dz * dz
}
