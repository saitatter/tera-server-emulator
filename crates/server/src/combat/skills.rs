// SPDX-License-Identifier: AGPL-3.0-only
//! Skill presses, connections, lock-on, cancel and the cast itself.

use super::*;

/// How long a held charge or press skill lasts without a release.
const HELD_SKILL_LIMIT_MS: u64 = 8_000;
/// Safety cap on a held block; release or an empty stamina pool ends it first.
const HELD_BLOCK_LIMIT_MS: u64 = 3_600_000;

/// `S_CREST_MESSAGE` type for a skill whose cooldown a passive or glyph reset.
const CREST_MESSAGE_COOLDOWN_RESET: u32 = 6;

pub(super) async fn handle_release_press_skill(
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
    visit.set_skill_hit_invincibility(None);
    visit.set_block_stance(None);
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
                Reach::area(range, info.attack_angle, 0),
                HitSpec::new(
                    Some(info),
                    info.impacts
                        .iter()
                        .map(|impact| impact.power)
                        .fold(0.0, f64::max),
                    mult,
                    info.hit_delay_ms.max(0) as u32,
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
pub(super) const MAX_LOCKED_TARGETS: usize = 16;

/// Accepts a lock-on target the caster can see: a living enemy NPC, or a player in the same
/// space for supportive lock-ons. A target is locked once.
pub(super) fn handle_lockon(
    npcs: WorldNpcs,
    visit: &mut Visit,
    packet: &[u8],
) -> io::Result<Vec<Vec<u8>>> {
    let req = C_CAN_LOCKON_TARGET::decode(packet)?;
    let space = visit.world_space();
    let target = req.Target;
    let valid_npc = visit.visible_npcs.contains(&target)
        && npcs
            .lock()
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

pub(super) fn handle_cancel_skill(visit: &mut Visit, packet: &[u8]) -> io::Result<Vec<Vec<u8>>> {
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
    visit.set_skill_hit_invincibility(None);
    visit.set_block_stance(None);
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

pub(super) fn handle_action_location(visit: &mut Visit, packet: &[u8]) -> io::Result<Vec<Vec<u8>>> {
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

fn emits_abnormality(skill: &tera_datacenter::PlayerSkill, abnormality_id: u32) -> bool {
    skill
        .connection_effect
        .is_some_and(|effect| effect.abnormality_id == abnormality_id)
        || skill
            .self_abnormalities
            .iter()
            .any(|effect| effect.abnormality_id == abnormality_id)
}

fn is_chain_marker_abnormality(
    catalog: &RuntimeCatalog,
    template: u32,
    button_skill: &tera_datacenter::PlayerSkill,
    abnormality_id: u32,
) -> bool {
    emits_abnormality(button_skill, abnormality_id)
        || button_skill.connections.iter().any(|rule| {
            catalog
                .combat
                .player_skill(template, rule.skill_id)
                .is_some_and(|target| emits_abnormality(target, abnormality_id))
        })
}

pub(super) fn connected_cast(
    catalog: &RuntimeCatalog,
    visit: &Visit,
    requested: u32,
) -> Option<(u32, u32, Option<u32>)> {
    let template = visit.template_id();
    let now = tokio::time::Instant::now();
    let previous = visit
        .combat
        .last_cast
        .as_ref()
        .filter(|cast| cast.expires_at > now);
    let previous_skill =
        previous.and_then(|cast| catalog.combat.player_skill(template, cast.skill_id));
    let mut button = catalog
        .combat
        .change_skill_button(template, requested)
        .unwrap_or(requested);
    let Some(mut button_skill) = catalog.combat.player_skill(template, button) else {
        return Some((requested, button, None));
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
            .filter_map(|rule| {
                catalog
                    .combat
                    .player_skill(template, rule.skill_id)
                    .map(|target| (target, rule.required_abnormality))
            })
            .collect::<Vec<_>>()
    };

    // Unwrap pure redirect / ChangeSkill wrappers (e.g. Valkyrie Slash 10199 -> 10100 or
    // 15100 during Ragnarok) before resolving the target skill's own combo connections.
    let mut redirected = false;
    if !button_skill.is_connect && button_skill.stage_durations_ms.is_empty() {
        let wrapper_target = candidates(button_skill)
            .first()
            .map(|&(target, _)| target)
            .or_else(|| {
                (button_skill.redirect_skill_id != 0)
                    .then(|| {
                        catalog
                            .combat
                            .player_skill(template, button_skill.redirect_skill_id)
                    })
                    .flatten()
            });
        if let Some(target) = wrapper_target {
            button = target.skill_id;
            button_skill = target;
            redirected = true;
        }
    }

    let mut matched = None;
    for (skill, required_abnormality) in candidates(button_skill) {
        if skill.is_connect
            && skill
                .connections
                .iter()
                .any(|rule| !rule.required_categories.is_empty())
        {
            if let Some((action, nested_abn)) = candidates(skill).first().copied() {
                let consumed = nested_abn
                    .filter(|&abn| is_chain_marker_abnormality(catalog, template, skill, abn));
                matched = Some((action, consumed));
                break;
            }
        } else if matched.is_none() {
            let consumed = required_abnormality
                .filter(|&abn| is_chain_marker_abnormality(catalog, template, button_skill, abn));
            matched = Some((skill, consumed));
        }
    }
    if let Some((action, consumed)) = matched {
        if button_skill.is_connect
            && previous.is_some_and(|cast| cast.button_id == button && cast.ready_at > now)
        {
            return None;
        }
        return Some((action.skill_id, button, consumed));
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
            return (prior.ready_at <= now).then_some((next, prior.button_id, None));
        }
    }
    if button_skill.is_connect
        && previous.is_some_and(|cast| cast.button_id == button && cast.ready_at > now)
    {
        return None;
    }
    if button_skill.redirect_skill_id != 0
        && button_skill.stage_durations_ms.is_empty()
        && catalog
            .combat
            .player_skill(template, button_skill.redirect_skill_id)
            .is_some()
    {
        return Some((button_skill.redirect_skill_id, button, None));
    }
    Some((if redirected { button } else { requested }, button, None))
}

pub(super) async fn play_skill(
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
    let Some((player_skill_id, button_id, consumed_abnormality)) =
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
    let hp_cost = skill_info.as_ref().map_or(0, |s| i64::from(s.hp_cost));
    let stamina_cost = skill_info
        .as_ref()
        .and_then(|skill| skill.stamina_cost)
        .unwrap_or(0)
        .max(0);
    let (stamina, stamina_max) = visit.stamina();
    // Riposte and Shield Counter (`afterDefenceSuccess="onlyAfter"`) answer a block.
    let follows_block = skill_info.as_ref().is_some_and(|s| s.only_after_defence);
    if follows_block && !visit.block_follow_up(false) {
        return Ok(vec![
            S_CANNOT_START_SKILL {
                SkillId: encode_action_skill_id(player_skill_id),
            }
            .encode()?,
        ]);
    }
    if hp_cost >= vitals.hp
        || mp_cost > vitals.mp
        || (stamina_cost > 0 && (stamina_max == 0 || stamina_cost > stamina))
    {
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

    // Apply passive skill cooldown resets (passivity type 76, e.g. Valkyrie Slash 4th hit
    // resetting Leaping Slash category 13006).
    if let Some(skill) = skill_info.as_ref() {
        let reset_categories =
            catalog.passive_cooldown_reset_categories(&visit.granted_passives(), &skill.categories);
        if !reset_categories.is_empty() {
            let mut cleared = Vec::new();
            visit.combat.skill_cooldowns.retain(|&cd_skill_id, queue| {
                let matches = catalog
                    .combat
                    .player_skill(template_id, cd_skill_id)
                    .is_some_and(|cd_skill| {
                        cd_skill
                            .categories
                            .iter()
                            .any(|cat| reset_categories.contains(cat))
                    });
                if matches && !queue.is_empty() {
                    cleared.push(cd_skill_id);
                    false
                } else {
                    true
                }
            });
            for cd_skill_id in cleared {
                frames.push(
                    S_START_COOLTIME_SKILL {
                        SkillId: encode_action_skill_id(cd_skill_id),
                        Milliseconds: 0,
                        UsedStacks: 0,
                        NextStackMilliseconds: 0,
                    }
                    .encode()?,
                );
                // The native "cooldown reset" banner and sound (`S_CREST_MESSAGE` type 6).
                frames.push(
                    S_CREST_MESSAGE {
                        Type: CREST_MESSAGE_COOLDOWN_RESET,
                        SkillId: cd_skill_id,
                        ..Default::default()
                    }
                    .encode()?,
                );
            }
        }
    }

    if follows_block {
        visit.block_follow_up(true);
    }
    if hp_cost > 0 || mp_cost > 0 {
        let updated = Vitals {
            hp: vitals.hp - hp_cost,
            mp: (vitals.mp - mp_cost).max(0),
            ..vitals
        };
        frames.extend(visit.apply_vitals(updated)?);
    }
    let stamina_recovery_delay_ms = skill_info
        .as_ref()
        .map_or(0, |s| s.stamina_recovery_delay_ms);
    if stamina_cost > 0 {
        let pool = visit.class_resource();
        frames.push(
            visit
                .combat
                .spend_stamina(pool, stamina_cost, stamina_recovery_delay_ms)?,
        );
    }

    let (_, current_xyz) = visit.location();
    // Skills without a destination (a Sorcerer Backstep sends zeros) still carry the client's
    // position and facing; replaying them from the server's last known location moved the
    // caster back to it.
    let (xyz, heading, dest) =
        if is_valid_coord(cast.xyz) && dist_sq(cast.xyz, current_xyz) <= 1500.0 * 1500.0 {
            let dest = if is_valid_coord(cast.dest) {
                cast.dest
            } else {
                cast.xyz
            };
            (cast.xyz, cast.heading, dest)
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
        s.self_abnormalities.iter().any(|effect| !effect.on_hit)
            && (s.is_non_damaging || s.total_atk <= 0.0)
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
    let speed = visit.attack_speed_multiplier();
    let scaled = |ms: i32| (ms as f32 / speed).round() as i32;
    let invincible_ms = skill_info
        .as_ref()
        .map_or(0, |s| scaled(s.invincible_ms.max(0)));
    let stage_durations = skill_info
        .as_ref()
        .filter(|s| !s.stage_durations_ms.is_empty())
        .map_or_else(
            || vec![invincible_ms.max(700)],
            |s| s.stage_durations_ms.iter().map(|&ms| scaled(ms)).collect(),
        );
    let mut stage_anim_seqs = skill_info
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
    // The historical server works out where a moving stage ends (the caster's position plus
    // the root motion along its facing) and sends it as the stage destination; the GF client
    // moves toward that point. A Backstep arrives without a destination, so it would play in
    // place. Terrain collision of the end point is not modelled.
    let dest = if moves_caster && root_motion_distance.abs() >= 10.0 && dist_sq(dest, xyz) < 1.0 {
        // With the full path free, the historical server sends no anim sequence: the client
        // plays the animation's own root motion. Explicit distances (only sent when terrain
        // cuts the path short) replace it, and the Backstep's -100 x 2 kept it in place.
        stage_anim_seqs.clear();
        let rad = f32::from(heading) * (std::f32::consts::PI / 32_768.0);
        [
            xyz[0] + rad.cos() * root_motion_distance,
            xyz[1] + rad.sin() * root_motion_distance,
            xyz[2],
        ]
    } else {
        dest
    };

    visit.combat.next_action_id = visit.combat.next_action_id.wrapping_add(1).max(1);
    let action_id = visit.combat.next_action_id;
    let block = skill_info.as_ref().and_then(|skill| skill.defence);
    let first_delay = if cast.held_input && block.is_some() {
        // A block lasts until it is released or its stamina runs out; the hour is only a cap.
        HELD_BLOCK_LIMIT_MS
    } else if cast.held_input {
        HELD_SKILL_LIMIT_MS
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
        Speed: speed,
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
    visit.set_skill_hit_invincibility(
        skill_info
            .as_ref()
            .and_then(|skill| skill.hit_invincibility.as_ref())
            .map(|window| {
                let now = now_stage.into_std();
                crate::online::SkillHitWindow {
                    time: (now + Duration::from_millis(scaled(window.start_ms as i32) as u64))
                        ..(now + Duration::from_millis(scaled(window.end_ms as i32) as u64)),
                    exception_categories: window.exception_categories.clone(),
                }
            }),
    );
    visit.set_block_stance(
        skill_info
            .as_ref()
            .and_then(|skill| skill.defence)
            .map(|defence| crate::online::BlockStance {
                skill_id: cast.skill_id,
                all_direction: defence.all_direction,
            }),
    );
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
            + Duration::from_millis(scaled(skill.rear_cancel_ms.saturating_sub(30) as i32) as u64),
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
        speed,
        moving: cast.moving,
        moves_caster,
        root_motion_distance,
        stage_anim_seqs,
        dest,
        target: cast.target,
        pressed: cast.held_input,
        hit_targets: HashSet::new(),
        stamina_drain: block
            .and_then(|block| block.stamina_drain)
            .filter(|_| cast.held_input && stamina_max > 0)
            .map(|drain| {
                (
                    drain,
                    now_stage + Duration::from_millis(u64::from(drain.first_ms)),
                )
            }),
        stamina_recovery_delay_ms,
    });
    for buff in skill_info
        .as_ref()
        .map_or(&[][..], |s| s.self_abnormalities.as_slice())
        .iter()
        .filter(|buff| !buff.on_hit)
    {
        visit.combat.pending_self_buffs.push((
            action_id,
            buff.abnormality_id,
            now_stage + Duration::from_millis(scaled(buff.delay_ms as i32) as u64),
        ));
    }
    visit.broadcast_space_except(&stage);
    frames.push(stage);
    if let Some(consumed) = consumed_abnormality {
        frames.extend(visit.end_abnormalities(|active| active == consumed)?);
    }
    if let Some((effect, duration)) = connection_effect {
        if effect.delay_ms == 0 {
            frames.extend(visit.apply_abnormality(effect.abnormality_id, duration)?);
        } else {
            visit.combat.pending_self_buffs.push((
                action_id,
                effect.abnormality_id,
                now_stage + Duration::from_millis(scaled(effect.delay_ms as i32) as u64),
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
        #[derive(Clone, Copy)]
        struct CastImpact {
            delay_ms: i32,
            reach: Reach,
            spec: HitSpec,
        }
        let impact = |delay_ms: i32, multiplier, power, reach, targeting_index: usize| CastImpact {
            delay_ms: scaled(delay_ms.max(0)),
            reach,
            spec: HitSpec::new(
                skill_info.as_ref(),
                power,
                base_mult * multiplier,
                delay_ms.max(0) as u32,
            )
            .with_targeting(targeting_index),
        };
        let mut impacts: Vec<_> = match skill_info.as_ref() {
            Some(s) if !s.impacts.is_empty() => s
                .impacts
                .iter()
                .enumerate()
                .map(|(targeting_index, i)| {
                    let m = if i.damage_multiplier > 0.0 {
                        i.damage_multiplier
                    } else {
                        1.0
                    };
                    let reach = i
                        .areas
                        .iter()
                        .filter(|area| area.radius > 0.0)
                        .max_by(|a, b| a.radius.total_cmp(&b.radius))
                        .map_or(Reach::area(range, angle, 0), |area| {
                            Reach::area(area.radius, area.angle, area.max_targets)
                        });
                    impact(i.delay_ms, m, i.power, reach, targeting_index)
                })
                .collect(),
            Some(s) => vec![impact(
                s.hit_delay_ms,
                1.0,
                0.0,
                Reach::area(range, angle, 0),
                0,
            )],
            None => vec![impact(0, 1.0, 0.0, Reach::area(range, angle, 0), 0)],
        };
        // The reference server deals no damage from areas without power, such as the t=0
        // lock-on entries. Keep zero-power targetings only when they author an air reaction
        // (e.g. Valkyrie Leaping Slash's aerial slam-down).
        if impacts.iter().any(|impact| impact.spec.power > 0.0) {
            impacts.retain(|impact| {
                impact.spec.power > 0.0
                    || tera_assets::skill_air_reaction(
                        template_id,
                        player_skill_id,
                        impact.spec.targeting_index as usize,
                    )
                    .is_some()
            });
        } else if impacts.iter().any(|impact| impact.delay_ms > 0) {
            impacts.retain(|impact| impact.delay_ms > 0);
        }
        let mut hit_targets = if cast.targets.is_empty() {
            vec![cast.target]
        } else {
            cast.targets.clone()
        };
        let mut origin = None;
        let now_tokio = tokio::time::Instant::now();
        // Server-spawned flying `userslug` projectiles (e.g. Sorcerer Arcane Pulse 40110..40113 ->
        // 40120..40123): emit `S_START_USER_PROJECTILE` / `S_END_USER_PROJECTILE` and schedule
        // hits along the projectile's flight path using the slug skill's authored `TotalAtk`.
        if let Some(slug) = tera_assets::user_projectile(visit.character().Class, player_skill_id) {
            let (dx, dy) = (dest[0] - xyz[0], dest[1] - xyz[1]);
            let aimed = (dx * dx + dy * dy).sqrt();
            let dir = if aimed > 1.0 {
                [dx / aimed, dy / aimed]
            } else {
                let rad = f32::from(heading) * (std::f32::consts::PI / 32_768.0);
                [rad.cos(), rad.sin()]
            };
            let start = [
                xyz[0] + dir[0] * slug.detach_distance,
                xyz[1] + dir[1] * slug.detach_distance,
                xyz[2] + slug.detach_height,
            ];
            let end = [
                start[0] + dir[0] * slug.range,
                start[1] + dir[1] * slug.range,
                start[2],
            ];
            let launch_delay_ms = scaled(slug.launch_delay_ms.max(0)).max(0);
            let launch_at = now_tokio + Duration::from_millis(launch_delay_ms as u64);
            visit.combat.next_projectile_id =
                visit.combat.next_projectile_id.wrapping_add(1).max(1);
            let proj_id = 0x0002_0000_0000_0000 | visit.combat.next_projectile_id;
            let start_frame = S_START_USER_PROJECTILE {
                GameId: visit.game_id(),
                TemplateId: template_id as i32,
                Unk1: 0,
                Id: proj_id,
                SkillId: u64::from(slug.slug_skill_id),
                X: start[0],
                Y: start[1],
                Z: start[2],
                DestX: end[0],
                DestY: end[1],
                DestZ: end[2],
                Speed: slug.speed,
                Distance: slug.range,
                Curve: false,
                ProjectileSpeed: 1.0,
            }
            .encode()?;
            if launch_delay_ms == 0 {
                visit.broadcast_space_except(&start_frame);
                frames.push(start_frame);
            } else {
                visit
                    .combat
                    .pending_projectiles
                    .push(PendingProjectileEvent {
                        due_at: launch_at,
                        action_id: Some(action_id),
                        frame: start_frame,
                    });
            }
            let slug_info = catalog
                .combat
                .player_skill(template_id, slug.slug_skill_id)
                .cloned();
            let slug_power = slug_info.as_ref().map_or(0.0, |s| s.total_atk.max(0.0));
            let hit_spec = HitSpec::new(
                slug_info.as_ref().or(skill_info.as_ref()),
                slug_power,
                base_mult,
                launch_delay_ms as u32,
            );
            let max_targets = if slug.piercing { 20 } else { 1 };
            let targets = npcs.lock().projectile_targets(
                visit.world_space(),
                &visit.visible_npcs,
                start,
                dir,
                slug.range,
                slug.radius + PROJECTILE_BODY_ALLOWANCE,
                max_targets,
            );
            let mut end_delay_ms = (slug.range / slug.speed.max(1.0) * 1000.0) as u64;
            let mut end_target = 0;
            for (target, flight) in targets {
                let travel_ms = (flight / slug.speed.max(1.0) * 1000.0) as u64;
                if !slug.piercing {
                    end_delay_ms = travel_ms;
                    end_target = target;
                }
                visit.combat.pending_hits.push(PendingHit {
                    due_at: launch_at + Duration::from_millis(travel_ms),
                    action_id,
                    skill_id: encode_action_skill_id(slug.slug_skill_id),
                    reach: Reach {
                        range: flight + slug.radius + PROJECTILE_BODY_ALLOWANCE,
                        angle: 360.0,
                        max_targets: 1,
                        explicit_only: true,
                    },
                    spec: hit_spec,
                    target,
                    origin: Some(start),
                });
            }
            let end_frame = S_END_USER_PROJECTILE {
                Id: proj_id,
                Unk1: false,
                Unk2: true,
                Target: end_target,
                ..Default::default()
            }
            .encode()?;
            visit
                .combat
                .pending_projectiles
                .push(PendingProjectileEvent {
                    due_at: launch_at + Duration::from_millis(end_delay_ms),
                    action_id: None,
                    frame: end_frame,
                });
            impacts.clear();
        } else if let Some(projectile) = skill_info.as_ref().and_then(|s| s.projectile) {
            // A bullet projectile skill's area is its flight range around the caster, not an
            // explosion there: it hits the first NPC on its path, when it gets there.
            let first_delay = impacts
                .iter()
                .map(|impact| impact.delay_ms)
                .min()
                .unwrap_or(0);
            match aim_projectile(&npcs, visit, projectile, xyz, heading, dest, cast.target) {
                Some((target, flight)) => {
                    let arrival = projectile.launch_delay_ms.max(0)
                        + (flight / projectile.speed.max(1.0) * 1000.0) as i32;
                    for impact in &mut impacts {
                        impact.delay_ms = arrival + (impact.delay_ms - first_delay);
                        impact.reach = Reach {
                            range: flight + projectile.radius + PROJECTILE_BODY_ALLOWANCE,
                            angle: 360.0,
                            max_targets: 1,
                            explicit_only: true,
                        };
                    }
                    hit_targets = vec![target];
                    origin = Some(xyz);
                }
                None => impacts.clear(),
            }
        }
        let impact_hits: Vec<_> = impacts
            .into_iter()
            .flat_map(|impact| hit_targets.iter().map(move |&target| (impact, target)))
            .collect();
        for (
            CastImpact {
                delay_ms,
                reach,
                spec,
            },
            target,
        ) in impact_hits
        {
            if delay_ms > 0 {
                visit.combat.pending_hits.push(PendingHit {
                    due_at: now_tokio + Duration::from_millis(delay_ms as u64),
                    action_id,
                    skill_id: cast.skill_id,
                    reach,
                    spec,
                    target,
                    origin,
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
                        reach,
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

/// Room for an NPC's body around a projectile's own radius. GF ships no NPC body radii.
const PROJECTILE_BODY_ALLOWANCE: f32 = 30.0;

/// The NPC a projectile hits and how far it flies to reach it. The client aims with the
/// cast's destination (its crosshair end point) or names a target; the projectile stops at
/// the end point, so it does not pass through the terrain the crosshair rests on.
fn aim_projectile(
    npcs: &WorldNpcs,
    visit: &Visit,
    projectile: tera_datacenter::ProjectileSpec,
    origin: [f32; 3],
    heading: i16,
    dest: [f32; 3],
    target: u64,
) -> Option<(u64, f32)> {
    let space = visit.world_space();
    let registry = npcs.lock();
    let reach = projectile.range + projectile.radius + PROJECTILE_BODY_ALLOWANCE;
    if target != 0
        && visit.visible_npcs.contains(&target)
        && let Some(xyz) = registry.npc_position(space, target)
    {
        let flight = dist_sq(origin, xyz).sqrt();
        if flight <= reach {
            return Some((target, flight));
        }
    }
    let (dx, dy) = (dest[0] - origin[0], dest[1] - origin[1]);
    let aimed = (dx * dx + dy * dy).sqrt();
    let (dir, length) = if aimed > 1.0 {
        ([dx / aimed, dy / aimed], aimed.min(projectile.range))
    } else {
        let rad = f32::from(heading) * (std::f32::consts::PI / 32_768.0);
        ([rad.cos(), rad.sin()], projectile.range)
    };
    registry.projectile_target(
        space,
        &visit.visible_npcs,
        origin,
        dir,
        length,
        projectile.radius + PROJECTILE_BODY_ALLOWANCE,
    )
}
