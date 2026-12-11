// SPDX-License-Identifier: AGPL-3.0-only
use super::*;

pub fn prepare_visual_npc(visit: &mut Visit, npc: QuestNpc) -> io::Result<Option<Vec<Vec<u8>>>> {
    if visit.vitals().hp <= 0 || visit.work_objects.active.is_some() {
        return Ok(None);
    }
    let (zone, xyz) = visit.location();
    let Some(game_id) = visit
        .work_objects
        .visible
        .iter()
        .find(|w| {
            w.available
                && !w.in_use
                && w.template.visual_npc == Some(npc)
                && in_range(zone, xyz, w.position)
        })
        .map(|w| w.game_id)
    else {
        return Ok(None);
    };
    start_prepare(visit, game_id).map(Some)
}

fn start_prepare(visit: &mut Visit, target_game_id: u64) -> io::Result<Vec<Vec<u8>>> {
    let (zone, xyz) = visit.location();
    let user = visit.game_id();
    let Some(work) = visit
        .work_objects
        .visible
        .iter_mut()
        .find(|w| w.game_id == target_game_id && w.available && !w.in_use)
    else {
        return Ok(Vec::new());
    };
    if !in_range(zone, xyz, work.position) {
        return Ok(Vec::new());
    }
    work.in_use = true;
    let prepare_ms = work.template.prepare_ms.min(30_000);
    let start_script = work.template.start_script_id;
    let social = work.template.social_motion_id;
    let game_id = work.game_id;
    visit.work_objects.active = Some(ActivePrepare {
        game_id,
        deadline: Instant::now() + Duration::from_millis(prepare_ms),
        origin: xyz,
    });
    let mut frames = vec![
        S_SET_WORKOBJECT {
            GameId: game_id,
            State: WORK_BUSY,
        }
        .encode()?,
        S_PREPARE_WORKOBJECT {
            User: user,
            WorkObject: game_id,
        }
        .encode()?,
    ];
    if start_script > 0 {
        frames.push(
            S_START_ACTION_SCRIPT {
                GameId: game_id,
                ScriptId: start_script,
                ..Default::default()
            }
            .encode()?,
        );
    }
    if social > 0 {
        frames.push(
            S_SOCIAL {
                Target: user,
                Animation: social as u32,
                ..Default::default()
            }
            .encode()?,
        );
    }
    Ok(frames)
}

/// Cancels a preparation when the user moves, like the historical
/// Cancels a work-object preparation: the object returns to ready and the social stops.
/// `destination` is the movement target of the location report: the client reports the start of
/// a walk with its current position and a distant destination, so both are checked.
pub fn on_movement(visit: &mut Visit, destination: [f32; 3]) -> io::Result<Vec<Vec<u8>>> {
    let (_, xyz) = visit.location();
    let away = |origin: [f32; 3], point: [f32; 3]| {
        let [dx, dy, dz] = std::array::from_fn(|i| origin[i] - point[i]);
        dx * dx + dy * dy + dz * dz > PREPARE_MOVE_TOLERANCE * PREPARE_MOVE_TOLERANCE
    };
    let moved = visit
        .work_objects
        .active
        .as_ref()
        .is_some_and(|active| away(active.origin, xyz) || away(active.origin, destination));
    if !moved {
        return Ok(Vec::new());
    }
    let Some(active) = visit.work_objects.active.take() else {
        return Ok(Vec::new());
    };
    let user = visit.game_id();
    let mut social = false;
    if let Some(work) = visit
        .work_objects
        .visible
        .iter_mut()
        .find(|w| w.game_id == active.game_id)
    {
        work.in_use = false;
        social = work.template.social_motion_id > 0;
    }
    let mut frames = vec![
        S_PREPARE_DONE_WORKOBJECT {
            User: user,
            WorkObject: active.game_id,
            Success: false,
        }
        .encode()?,
        S_SET_WORKOBJECT {
            GameId: active.game_id,
            State: WORK_READY,
        }
        .encode()?,
    ];
    if social {
        frames.push(S_SOCIAL_CANCEL { Target: user }.encode()?);
    }
    Ok(frames)
}

pub async fn dispatch(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
    code: u16,
    packet: &[u8],
) -> io::Result<Vec<Vec<u8>>> {
    if code == opcode::C_PREPARE_WORKOBJECT {
        if visit.vitals().hp <= 0 || visit.work_objects.active.is_some() {
            return Ok(Vec::new());
        }
        let req = C_PREPARE_WORKOBJECT::decode(packet)?;
        return start_prepare(visit, req.GameId);
    }

    if code == opcode::C_END_MOVIE {
        let req = C_END_MOVIE::decode(packet)?;
        let owner = visit.character().Id;
        let rules = catalog.clone();
        let advanced = with_database(db.clone(), move |store| {
            let rows = store.quest_journal(owner).map_err(io::Error::other)?;
            let mut changed = false;
            for row in rows.into_iter().filter(|r| !r.completed && r.step > 0) {
                let Some(quest) = rules.quest(row.id) else {
                    continue;
                };
                let Some(task) = quest.task(row.step) else {
                    continue;
                };
                if task.kind() != 9 || task.movie_id != req.Movie {
                    continue;
                }
                let next_task = task
                    .next_id
                    .and_then(|id| (id > task.id).then(|| quest.task(id)).flatten());
                let (next_step, next_count) = next_task
                    .map(|t| (t.id, t.target_count().unwrap_or(0)))
                    .unwrap_or((0, 0));
                let complete = next_task.is_none() && quest.auto_complete;
                if store
                    .advance_quest(
                        owner,
                        row.id,
                        task.id,
                        &QuestTransition {
                            next_step,
                            next_target_count: next_count,
                            complete,
                            effects: QuestEffects::default(),
                        },
                    )
                    .map_err(io::Error::other)?
                    .is_some()
                {
                    changed = true;
                }
            }
            Ok(changed)
        })
        .await?;
        let mut frames = Vec::new();
        if advanced {
            frames.extend(journal::refresh(db.clone(), catalog.clone(), visit).await?);
            frames.extend(dialog::refresh_markers(db.clone(), catalog.clone(), visit).await?);
            frames.extend(sync(db, catalog, visit).await?);
        }
        return Ok(frames);
    }

    Ok(Vec::new())
}
