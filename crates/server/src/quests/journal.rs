// SPDX-License-Identifier: AGPL-3.0-only

use std::{collections::HashSet, io, sync::Arc};

use tera_database::Store;
use tera_datacenter::RuntimeCatalog;
use tera_protocol::{opcode, packets::*, wire::Packet};

use crate::{
    persistence::{Database, with_database},
    social::system_chat,
    world::Visit,
};

fn find_npc_marker(
    catalog: &RuntimeCatalog,
    npc: tera_datacenter::QuestNpc,
    zone: i32,
    origin: [f32; 3],
) -> Option<(i32, [f32; 3])> {
    catalog
        .combat
        .spawns(zone)
        .iter()
        .filter(|spawn| spawn.npc == npc)
        .min_by(|a, b| {
            let da = (a.xyz[0] - origin[0]).powi(2) + (a.xyz[1] - origin[1]).powi(2);
            let db = (b.xyz[0] - origin[0]).powi(2) + (b.xyz[1] - origin[1]).powi(2);
            da.total_cmp(&db)
        })
        .map(|spawn| (spawn.zone_id, spawn.xyz))
}

fn snapshot(
    db: &Store,
    catalog: &RuntimeCatalog,
    owner: i32,
    zone: i32,
    origin: [f32; 3],
    hidden: &HashSet<i32>,
) -> io::Result<Vec<Vec<u8>>> {
    let rows = db.quest_journal(owner).map_err(io::Error::other)?;
    let mut quests = Vec::new();
    let mut completed = Vec::new();
    for row in rows {
        let Some(quest) = catalog.quest(row.id) else {
            continue;
        };
        if row.completed {
            if quest.is_mission {
                completed.push(CompletedMissionEntry { QuestId: row.id });
            }
            continue;
        }
        let Some(task) = quest.task(row.step) else {
            continue;
        };
        let mut counts = vec![0; task.objectives()];
        match counts.as_mut_slice() {
            [] => {}
            [only] => {
                *only = if task.delivers_work_sample() {
                    1
                } else {
                    row.progress
                }
            }
            multiple => db
                .quest_objectives(owner, row.id, task.id, multiple)
                .map_err(io::Error::other)?,
        }
        let mut dialogs = Vec::new();
        let targets: Vec<_> = if row.step == 0 {
            quest.turn_in_npc().into_iter().collect()
        } else {
            task.incomplete_target_npcs(&counts)
                .into_iter()
                .take(8)
                .collect()
        };
        for target in targets {
            let marker = if row.step != 0 && task.kind() == 1 {
                task.position
                    .map(|p| (p.zone_id, [p.x, p.y, p.z]))
                    .or_else(|| find_npc_marker(catalog, target, zone, origin))
            } else {
                find_npc_marker(catalog, target, zone, origin)
                    .or_else(|| task.position.map(|p| (p.zone_id, [p.x, p.y, p.z])))
            };
            if let Some((marker_zone, [x, y, z])) = marker {
                dialogs.push(QuestDialogEntry {
                    X: x,
                    Y: y,
                    Z: z,
                    Zone: marker_zone,
                    HuntingZoneId: i32::from(target.hunting_zone_id),
                    TemplateId: target.template_id as i32,
                });
            }
        }
        if row.step != 0
            && matches!(task.kind(), 5 | 8)
            && let Some(pos) = task.position
        {
            dialogs.push(QuestDialogEntry {
                X: pos.x,
                Y: pos.y,
                Z: pos.z,
                Zone: pos.zone_id,
                ..Default::default()
            });
        }
        if row.step != 0 && task.kind() == 3 {
            let mut best: Option<(bool, f32, tera_datacenter::QuestPosition)> = None;
            for work_id in task.work_object_ids() {
                if let Some(work) = catalog.work_object(work_id) {
                    for &pos in &work.locations {
                        let same_zone = pos.zone_id == zone;
                        let dist = (pos.x - origin[0]).powi(2) + (pos.y - origin[1]).powi(2);
                        let better = match best {
                            None => true,
                            Some((best_same, best_dist, _)) => {
                                (same_zone && !best_same)
                                    || (same_zone == best_same && dist < best_dist)
                            }
                        };
                        if better {
                            best = Some((same_zone, dist, pos));
                        }
                    }
                }
            }
            if let Some((_, _, pos)) = best {
                dialogs.push(QuestDialogEntry {
                    X: pos.x,
                    Y: pos.y,
                    Z: pos.z,
                    Zone: pos.zone_id,
                    ..Default::default()
                });
            }
        }
        quests.push(QuestInfoEntry {
            Dialogs: dialogs,
            Id: row.id,
            DbId: row.id,
            Step: task.id,
            Goals: counts
                .into_iter()
                .map(|count| QuestGoalEntry { Count: count })
                .collect(),
            ShowTracker: !hidden.contains(&row.id),
            ..Default::default()
        });
    }
    Ok(vec![
        S_CLEAR_QUEST_INFO::default().encode()?,
        S_CLEAR_WORLD_QUEST_VILLAGER_INFO::default().encode()?,
        S_COMPLETED_MISSION_INFO {
            Missions: completed,
        }
        .encode()?,
        S_QUEST_INFO { Quests: quests }.encode()?,
    ])
}

pub async fn refresh(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &Visit,
) -> io::Result<Vec<Vec<u8>>> {
    let owner = visit.character().Id;
    let (zone, origin) = visit.location();
    let hidden = visit.hidden_tracked_quests.clone();
    with_database(db, move |db| {
        snapshot(db, &catalog, owner, zone, origin, &hidden)
    })
    .await
}

pub async fn initial(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &Visit,
) -> io::Result<Vec<Vec<u8>>> {
    let mut frames = skills(db.clone(), catalog.clone(), visit).await?;
    let owner = visit.character().Id;
    let (zone, origin) = visit.location();
    let hidden = visit.hidden_tracked_quests.clone();
    frames.extend(
        with_database(db, move |db| {
            let mut frames = Vec::new();
            // Auto-start Stepstone Isle opening storyline quest (#59901) & intro cinematic
            // (3001 = A_Island_SC01) for a fresh character entering Tangle Point (zone 5).
            if zone == 5
                && db
                    .quest_journal(owner)
                    .map_err(io::Error::other)?
                    .is_empty()
                && let Some(first_task) = catalog
                    .quest(59901)
                    .and_then(|quest| quest.first_task())
                    .filter(|task| task.kind() == 1)
                && let Some(target_count) = first_task.target_count()
                && db
                    .accept_quest(
                        owner,
                        tera_database::QuestStart {
                            id: 59901,
                            step: first_task.id,
                            target_count,
                        },
                    )
                    .map_err(io::Error::other)?
            {
                frames.push(S_PLAY_MOVIE { Movie: 3001 }.encode()?);
            }
            frames.extend(snapshot(db, &catalog, owner, zone, origin, &hidden)?);
            frames.push(S_DAILY_QUEST_COMPLETE_COUNT::default().encode()?);
            Ok(frames)
        })
        .await?,
    );
    Ok(frames)
}

pub async fn skills(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &Visit,
) -> io::Result<Vec<Vec<u8>>> {
    let character = visit.character();
    let owner = character.Id;
    let skills = catalog.granted_skills(
        character.Class,
        character.Level,
        visit.template_id(),
        character.Race,
        character.Gender,
    );
    with_database(db, move |db| {
        let mut present: HashSet<_> = skills.iter().map(|&(id, _)| id).collect();
        let learned = db.learned_skills(owner).map_err(io::Error::other)?;
        let skills = skills
            .into_iter()
            .chain(
                learned
                    .into_iter()
                    .filter(|&id| present.insert(id))
                    .map(|id| (id, true)),
            )
            .map(|(id, active)| SkillListEntry {
                Id: id,
                Active: active,
            })
            .collect();
        Ok(vec![S_SKILL_LIST { Skills: skills }.encode()?])
    })
    .await
}

pub async fn dispatch(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
    code: u16,
    packet: &[u8],
) -> io::Result<Vec<Vec<u8>>> {
    let owner = visit.character().Id;
    if code == opcode::C_REQUEST_SHARE_QUEST {
        let Ok(request) = C_REQUEST_SHARE_QUEST::decode(packet) else {
            return Ok(Vec::new());
        };
        let active = with_database(db, move |db| {
            Ok::<_, io::Error>(
                db.quest_journal(owner)
                    .map_err(io::Error::other)?
                    .into_iter()
                    .any(|quest| quest.id == request.QuestId && !quest.completed),
            )
        })
        .await?;
        if active {
            visit.share_quest(request.QuestId);
        }
        return Ok(Vec::new());
    }
    if code == opcode::C_ANS_QUEST_SHARE {
        let Ok(answer) = C_ANS_QUEST_SHARE::decode(packet) else {
            return Ok(Vec::new());
        };
        let Some(quest_id) = visit.take_quest_share() else {
            return Ok(Vec::new());
        };
        if answer.Accept
            && crate::dialog::accept_quest(db.clone(), &catalog, visit, quest_id, None).await?
        {
            return refresh(db, catalog, visit).await;
        }
        return Ok(Vec::new());
    }
    if code == opcode::C_SKILL_LEARN_REQUEST {
        let Ok(request) = C_SKILL_LEARN_REQUEST::decode(packet) else {
            return Ok(Vec::new());
        };
        if request.Id == 0 {
            return Ok(Vec::new());
        }
        let skill_id = u64::from(request.Id);
        with_database(db.clone(), move |db| {
            db.learn_skill(owner, skill_id).map_err(io::Error::other)
        })
        .await?;
        let mut frames = vec![
            S_SKILL_LEARN_RESULT {
                Success: true,
                NewSkill: request.Id,
                ..Default::default()
            }
            .encode()?,
        ];
        frames.extend(skills(db, catalog, visit).await?);
        return Ok(frames);
    }
    if code == opcode::C_TOGGLE_TASK_INFO_WINDOW {
        let Ok(request) = C_TOGGLE_TASK_INFO_WINDOW::decode(packet) else {
            return Ok(Vec::new());
        };
        let ids = with_database(db, move |db| {
            let rows = db.quest_journal(owner).map_err(io::Error::other)?;
            let requested: Vec<i32> = rows
                .into_iter()
                .filter(|quest| {
                    !quest.completed && (request.IsGroup || quest.id as u32 == request.Id)
                })
                .map(|quest| quest.id)
                .collect();
            db.set_quest_tracker_visibility(owner, &requested, request.Show)
                .map_err(io::Error::other)
        })
        .await?;
        let mut frames = Vec::new();
        for id in ids {
            if request.Show {
                visit.hidden_tracked_quests.remove(&id);
            } else {
                visit.hidden_tracked_quests.insert(id);
            }
            frames.push(
                S_TOGGLE_TASK_INFO_WINDOW {
                    QuestId: id as u32,
                    DbId: id as u32,
                    Show: request.Show,
                }
                .encode()?,
            );
        }
        return Ok(frames);
    }

    let Ok(request) = C_CANCEL_QUEST::decode(packet) else {
        return Ok(Vec::new());
    };
    let ids: Vec<_> = request
        .Quests
        .into_iter()
        .filter_map(|quest| i32::try_from(quest.QuestId).ok())
        .collect();
    let (zone, origin) = visit.location();
    let hidden = visit.hidden_tracked_quests.clone();
    let (abandoned, frames) = with_database(db, move |db| {
        let abandoned = db.abandon_quests(owner, &ids).map_err(io::Error::other)?;
        let frames = if abandoned.is_empty() {
            Vec::new()
        } else {
            snapshot(db, &catalog, owner, zone, origin, &hidden)?
        };
        Ok((abandoned, frames))
    })
    .await?;
    let mut frames = frames;
    for id in abandoned {
        visit.hidden_tracked_quests.remove(&id);
        frames.extend(system_chat(&format!("Abandoned Quest #{id}."))?);
    }
    Ok(frames)
}
