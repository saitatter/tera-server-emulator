// SPDX-License-Identifier: AGPL-3.0-only

use super::{
    NEXT_WORLD_NPC_ID, NpcRegistry, NpcVisibility, SpawnedNpc, VisibleWorldNpc, WorldSpace,
    dist_sq_2d, game_id,
};
use std::{
    collections::{HashMap, HashSet},
    sync::atomic::Ordering,
    time::{Duration, Instant},
};
use tera_database::SavedQuest;
use tera_datacenter::{NpcSpawn, NpcTemplate, RuntimeCatalog, WorkNpcSpawn};
use tera_protocol::packets::S_SPAWN_NPC;

/// Area-of-interest cell edge. The historical server shares objects across the 3×3 block of
/// cells around a player, or 5×5 for `isWideBroadcaster` templates, so one cell is the distance
/// at which an NPC is always visible.
const AOI_CELL: f32 = 2_048.0;
/// Extra distance before a visible NPC is removed again, so walking along a boundary does not
/// spawn and despawn the same NPC repeatedly.
const AOI_DESPAWN_MARGIN: f32 = 512.0;
const NPC_SPAWN_GRACE: Duration = Duration::from_millis(1_500);

/// Squared spawn and despawn distances for a template.
fn aoi_ranges_sq(template: &NpcTemplate) -> (f32, f32) {
    let cells = if template.wide_broadcaster { 2.0 } else { 1.0 };
    let spawn = AOI_CELL * cells;
    let despawn = spawn + AOI_DESPAWN_MARGIN;
    (spawn * spawn, despawn * despawn)
}

impl SpawnedNpc {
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
            WalkSpeed: self.walk_speed(),
            RunSpeed: self.run_speed(),
            NpcName: self.template.name.clone(),
            ..Default::default()
        }
    }
}

impl NpcRegistry {
    pub fn ensure_space(&mut self, space: WorldSpace, catalog: &RuntimeCatalog) {
        if !self.initialized_spaces.insert(space) {
            return;
        }
        let encounter_npcs: HashSet<_> = catalog
            .encounter_stages(space.zone_id())
            .flat_map(|(_, spawns)| spawns.iter().map(|spawn| spawn.npc))
            .collect();
        for spawn in catalog.combat.spawns(space.zone_id()) {
            if !encounter_npcs.contains(&spawn.npc) {
                self.insert_spawn(space, catalog, spawn, None);
            }
        }
    }

    pub(super) fn insert_spawn(
        &mut self,
        space: WorldSpace,
        catalog: &RuntimeCatalog,
        spawn: &NpcSpawn,
        work_origin: Option<(i32, [f32; 3])>,
    ) -> Option<&mut SpawnedNpc> {
        let template = catalog.combat.npc(spawn.npc)?.clone();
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
                next_balloon_at: None,
                wander_target: None,
                wander_rng: crate::damage::SplitMix(id),
                alert_target: None,
                returning: false,
                engage_after: None,
                aggro_target: None,
                active_attack: None,
                air_reaction_until: None,
                next_attack_at: None,
                combat_ai: Default::default(),
                attacks_started: 0,
                respawn_at: None,
                encounter: None,
                work_origin,
                abnormalities: Vec::new(),
                event_territory: None,
                hp_events_fired: Vec::new(),
                npc_target: None,
                last_player_attacker: None,
            },
        );
        self.npcs.get_mut(&id)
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
    ) -> NpcVisibility {
        self.ensure_space(space, catalog);
        let mut result = NpcVisibility::default();
        let now = tokio::time::Instant::now();
        if matches!(space, WorldSpace::Solo(..)) {
            self.sync_encounters(space, catalog, known, already_visible, &mut result, now);
        }
        for npc in self.npcs.values_mut() {
            if npc.space != space || !npc.alive {
                continue;
            }
            if let Some((_, at)) = npc.encounter
                && at > now
            {
                result.next_encounter_spawn =
                    Some(result.next_encounter_spawn.map_or(at, |old| old.min(at)));
                continue;
            }
            // Encounter and event spawns exist because the scene asked for them.
            let visible_by_phase = npc.encounter.is_some()
                || npc.event_territory.is_some()
                || is_npc_visible(&npc.template, known);
            if !visible_by_phase {
                if already_visible.remove(&npc.game_id) {
                    npc.alert_target = None;
                    npc.aggro_target = None;
                    npc.active_attack = None;
                    npc.combat_ai.reset();
                    result.despawned.push((npc.game_id, npc.xyz));
                }
                continue;
            }
            let d2 = dist_sq_2d(npc.xyz, origin);
            let (spawn_sq, despawn_sq) = aoi_ranges_sq(&npc.template);
            if d2 > despawn_sq {
                if already_visible.remove(&npc.game_id) {
                    result.despawned.push((npc.game_id, npc.xyz));
                }
                continue;
            }
            if d2 <= spawn_sq && already_visible.insert(npc.game_id) {
                if npc.aggro_target.is_none() {
                    npc.engage_after = Some(Instant::now() + NPC_SPAWN_GRACE);
                }
                if !npc.template.is_villager {
                    tracing::debug!(
                        target: "npc",
                        "Spawning {}:{} (gid={:#x}, shape={}) at ({:.0},{:.0},{:.0}) dist={:.0}",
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
                result.spawned.push(VisibleWorldNpc {
                    game_id: npc.game_id,
                    npc: npc.template.key,
                    xyz: npc.xyz,
                    is_villager: npc.template.is_villager,
                    packet: npc.spawn_packet(),
                });
            }
        }
        result
    }

    fn sync_encounters(
        &mut self,
        space: WorldSpace,
        catalog: &RuntimeCatalog,
        known: &HashMap<i32, &SavedQuest>,
        visible: &mut HashSet<u64>,
        result: &mut NpcVisibility,
        now: tokio::time::Instant,
    ) {
        let mut pending: Vec<_> = catalog
            .encounter_stages(space.zone_id())
            .filter(|&((quest, task), _)| {
                known
                    .get(&quest)
                    .is_some_and(|row| !row.completed && row.step == task)
            })
            .flat_map(|(_, spawns)| spawns.iter().copied())
            .collect();
        self.npcs.retain(|_, npc| {
            let Some((spawn, _)) = npc.encounter.filter(|_| npc.space == space) else {
                return true;
            };
            if let Some(index) = pending.iter().position(|row| *row == spawn) {
                pending.swap_remove(index);
                return true;
            }
            if visible.remove(&npc.game_id) && npc.alive {
                result.despawned.push((npc.game_id, npc.xyz));
            }
            false
        });
        for spawn in pending {
            let position = spawn.position;
            let placement = NpcSpawn {
                zone_id: position.zone_id,
                npc: spawn.npc,
                xyz: [position.x, position.y, position.z],
                heading: spawn.heading,
                passive: false,
                patrol_points: Vec::new(),
            };
            if let Some(npc) = self.insert_spawn(space, catalog, &placement, None) {
                npc.template.is_boss |= spawn.boss;
                npc.encounter = Some((
                    spawn,
                    now + Duration::from_millis(u64::from(spawn.delay_ms)),
                ));
            }
        }
    }
}

fn is_npc_visible(template: &NpcTemplate, known: &HashMap<i32, &SavedQuest>) -> bool {
    if template.appear_quest_id > 0 {
        let Some(appear) = known.get(&template.appear_quest_id) else {
            return false;
        };
        let appeared = if template.appear_quest_task_id > 0 {
            appear.completed
                || appear.step == 0
                || appear.step > template.appear_quest_task_id
                || (!template.appear_after_task && appear.step == template.appear_quest_task_id)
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

#[cfg(test)]
mod tests {
    use super::*;
    use tera_datacenter::QuestNpc;

    #[test]
    fn bertell_remains_visible_until_the_first_rescue_objective_is_done() {
        let temp = tempfile::tempdir().unwrap();
        std::fs::write(
            temp.path().join("npcs.tsv"),
            "header\n599\t161\t720480\t1\t100\t1\t1\tBertell\n",
        )
        .unwrap();
        let mut catalog = RuntimeCatalog::from_cache(temp.path()).unwrap();
        catalog.load_embedded_world_content().unwrap();
        let npc = catalog
            .combat
            .npc(QuestNpc {
                hunting_zone_id: 599,
                template_id: 161,
            })
            .unwrap();
        let quest = |id, step| SavedQuest {
            id,
            step,
            progress: 0,
            target_count: 1,
            completed: false,
            terminal_task: None,
        };
        let prior = quest(59909, 4);
        let accepted = quest(59912, 1);
        let departed = quest(59912, 2);
        let mut journal = HashMap::from([(prior.id, &prior)]);
        assert!(is_npc_visible(npc, &journal));
        journal.insert(accepted.id, &accepted);
        assert!(is_npc_visible(npc, &journal));
        journal.insert(departed.id, &departed);
        assert!(!is_npc_visible(npc, &journal));
    }
}
