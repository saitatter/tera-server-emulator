// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    collections::HashSet,
    io,
    sync::{
        Arc,
        atomic::{AtomicU64, Ordering},
    },
    time::Duration,
};

use tera_database::{QuestEffects, QuestItemChange, QuestTransition, QuestTravel};
use tera_datacenter::{QuestNpc, QuestPosition, QuestWorkObject, RuntimeCatalog, WorkOutcome};
use tera_protocol::{opcode, packets::*, wire::Packet};
use tokio::time::Instant;

use crate::{
    dialog,
    fallbacks::{Fallback, TravelReason},
    inventory,
    npcs::{WorldNpcs, dist_sq_2d},
    online::WorkEvent,
    persistence::{Database, with_database},
    quests::{self, journal},
    world::Visit,
};

const WORK_RANGE_SQ: f32 = 350.0 * 350.0;
// Work object states: preparation starts only from 2 and moves to 1; a finished work leaves
// the object in 0, and a failed start or a reset returns it to 2. The client draws the
// interaction arrow and sends `C_PREPARE_WORKOBJECT` only for state 2.
const WORK_READY: u32 = 2;
const WORK_BUSY: u32 = 1;
const WORK_INACTIVE: u32 = 0;
static NEXT_WORK_ID: AtomicU64 = AtomicU64::new(0x0000_E000_0000_0001);

struct VisibleWork {
    game_id: u64,
    template: QuestWorkObject,
    position: QuestPosition,
    in_use: bool,
    available: bool,
}

struct ActivePrepare {
    game_id: u64,
    deadline: Instant,
    /// Where the user stood when preparation started; moving away cancels it.
    origin: [f32; 3],
}

struct PendingWorkTeleport {
    deadline: Instant,
    zone_id: i32,
    xyz: [f32; 3],
    heading: i16,
}

fn departure_script_delay(script_id: u32) -> Duration {
    if cfg!(test) {
        return Duration::from_millis(100);
    }
    let ms = match script_id {
        5990001 => 5000,
        40000 => 4200,
        5990009 | 9507006 => 3000,
        _ => 3000,
    };
    Duration::from_millis(ms)
}

/// Movement tolerated during preparation before it counts as walking away (client jitter).
const PREPARE_MOVE_TOLERANCE: f32 = 10.0;

#[derive(Default)]
pub struct WorkObjects {
    visible: Vec<VisibleWork>,
    active: Option<ActivePrepare>,
    pending_teleport: Option<PendingWorkTeleport>,
    playing_movies: HashSet<(i32, i32)>,
    blocked_teleports: HashSet<(i32, i32)>,
}

impl WorkObjects {
    pub fn departing(&self) -> bool {
        self.pending_teleport.is_some()
    }

    pub fn deadline(&self) -> Option<Instant> {
        match (
            self.active.as_ref().map(|a| a.deadline),
            self.pending_teleport.as_ref().map(|p| p.deadline),
        ) {
            (Some(a), Some(b)) => Some(a.min(b)),
            (a, b) => a.or(b),
        }
    }

    pub fn clear(&mut self) {
        self.visible.clear();
        self.active = None;
        self.pending_teleport = None;
        self.playing_movies.clear();
        self.blocked_teleports.clear();
    }
}

pub async fn sync(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
) -> io::Result<Vec<Vec<u8>>> {
    let owner = visit.character().Id;
    let mut frames = Vec::new();
    let mut teleported = false;

    // 1. Handle automatic Teleport (kind == 10) tasks first.
    let rows = quests::load_journal(db.clone(), owner).await?;

    for row in rows.iter().filter(|r| !r.completed && r.step > 0) {
        let Some(quest) = catalog.quest(row.id) else {
            continue;
        };
        let Some(task) = quest.task(row.step) else {
            continue;
        };
        if task.kind() != 10 {
            continue;
        }
        let Some(dest) = task.destination else {
            if visit
                .work_objects
                .blocked_teleports
                .insert((row.id, task.id))
            {
                visit.fallback_usage.record(Fallback::QuestTeleport {
                    quest_id: row.id,
                    task_id: task.id,
                    reason: TravelReason::MissingDestination,
                });
            }
            continue;
        };
        let next_task = task
            .next_id
            .and_then(|id| (id > task.id).then(|| quest.task(id)).flatten());
        let (next_step, next_count) = next_task
            .map(|t| (t.id, t.target_count().unwrap_or(0)))
            .unwrap_or((0, 0));
        let heading = task.arrival_heading.unwrap_or(visit.heading());
        let quest_id = row.id;
        let expected_step = task.id;
        let complete = next_task.is_none() && quest.auto_complete;
        let advanced = with_database(db.clone(), move |store| {
            store
                .advance_quest(
                    owner,
                    quest_id,
                    expected_step,
                    &QuestTransition {
                        next_step,
                        next_target_count: next_count,
                        complete,
                        effects: QuestEffects {
                            travel: Some(QuestTravel {
                                zone: dest.zone_id,
                                xyz: [dest.x, dest.y, dest.z],
                                heading,
                            }),
                            ..Default::default()
                        },
                    },
                )
                .map_err(io::Error::other)
        })
        .await?;
        if advanced.is_some() {
            if task.arrival_heading.is_none() {
                visit.fallback_usage.record(Fallback::QuestTeleport {
                    quest_id,
                    task_id: expected_step,
                    reason: TravelReason::RetainedHeading,
                });
            }
            frames.extend(journal::refresh(db.clone(), catalog.clone(), visit).await?);
            frames.extend(visit.teleport_to(dest.zone_id, [dest.x, dest.y, dest.z], heading)?);
            teleported = true;
            break;
        }
    }
    if teleported {
        return Ok(frames);
    }

    // No teleport advanced the journal, so `rows` is still current for visible WorkObjects
    // (kind == 3) and Movie triggers (kind == 9).

    let (zone, _) = visit.location();
    let recover_items: Vec<_> = rows
        .iter()
        .filter(|row| !row.completed && row.step > 0)
        .filter_map(|row| {
            let quest = catalog.quest(row.id)?;
            Some((quest, quest.task(row.step)?))
        })
        .flat_map(|(quest, task)| {
            quest
                .starting_items
                .iter()
                .filter(move |item| !task.use_item_credits(item.item_id).is_empty())
        })
        .map(|item| tera_database::QuestItemChange {
            item: item.item_id,
            amount: item.amount,
            restore_missing: true,
        })
        .collect();
    if !recover_items.is_empty()
        && with_database(db.clone(), move |store| {
            store
                .restore_quest_items(owner, &recover_items)
                .map_err(io::Error::other)
        })
        .await?
    {
        frames.extend(inventory::initial(db.clone(), catalog.clone(), visit).await?);
    }
    // (template, position, interactive). Objects of an active work task are interactive.
    let mut desired: Vec<(QuestWorkObject, QuestPosition, bool)> = Vec::new();
    for row in rows.iter().filter(|r| !r.completed && r.step > 0) {
        let Some(quest) = catalog.quest(row.id) else {
            continue;
        };
        let Some(task) = quest.task(row.step) else {
            continue;
        };
        if task.kind() == 3 {
            for work_id in task.work_object_ids() {
                if let Some(work) = catalog.work_object(work_id)
                    && work.quest_id == row.id
                    && task.id >= work.first_task
                    && task.id <= work.last_task
                {
                    for &pos in work.locations.iter().filter(|p| p.zone_id == zone) {
                        desired.push((work.clone(), pos, true));
                    }
                }
            }
        } else if task.kind() == 9
            && task.movie_id > 0
            && visit.work_objects.playing_movies.insert((row.id, task.id))
        {
            frames.push(
                S_PLAY_MOVIE {
                    Movie: task.movie_id,
                }
                .encode()?,
            );
        }
    }
    // The historical server places these objects permanently in their territory, so every
    // player sees them; only the quest decides whether they can be used. Objects that despawn
    // after their work keep following the task window.
    for work in catalog
        .work_objects()
        .filter(|work| work.stays_after_work())
    {
        for &pos in work.locations.iter().filter(|p| p.zone_id == zone) {
            if !desired
                .iter()
                .any(|(t, p, _)| t.template_id == work.template_id && *p == pos)
            {
                desired.push((work.clone(), pos, false));
            }
        }
    }

    let mut retained = Vec::new();
    for mut existing in visit.work_objects.visible.drain(..) {
        if let Some(index) = desired.iter().position(|(t, p, _)| {
            t.template_id == existing.template.template_id && *p == existing.position
        }) {
            let (_, _, interactive) = desired.remove(index);
            if existing.available != interactive && !existing.in_use {
                existing.available = interactive;
                frames.push(
                    S_SET_WORKOBJECT {
                        GameId: existing.game_id,
                        State: if interactive {
                            WORK_READY
                        } else {
                            WORK_INACTIVE
                        },
                    }
                    .encode()?,
                );
            }
            retained.push(existing);
        } else {
            if visit
                .work_objects
                .active
                .as_ref()
                .is_some_and(|a| a.game_id == existing.game_id)
            {
                visit.work_objects.active = None;
            }
            frames.push(
                S_DESPAWN_WORKOBJECT {
                    GameId: existing.game_id,
                    ..Default::default()
                }
                .encode()?,
            );
        }
    }
    visit.work_objects.visible = retained;

    // Spawn newly required work objects.
    for (template, position, interactive) in desired {
        let game_id = NEXT_WORK_ID.fetch_add(1, Ordering::Relaxed);
        let state = if interactive {
            WORK_READY
        } else {
            WORK_INACTIVE
        };
        frames.push(
            S_SPAWN_WORKOBJECT {
                GameId: game_id,
                TemplateId: template.template_id,
                X: position.x,
                Y: position.y,
                Z: position.z,
                Heading: catalog
                    .work_object_heading(template.template_id, position)
                    .unwrap_or_default(),
                Status: state as i32,
                ..Default::default()
            }
            .encode()?,
        );
        frames.push(
            S_SET_WORKOBJECT {
                GameId: game_id,
                State: state,
            }
            .encode()?,
        );
        visit.work_objects.visible.push(VisibleWork {
            game_id,
            template,
            position,
            in_use: false,
            available: interactive,
        });
    }

    Ok(frames)
}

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

pub async fn tick(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    npcs: &WorldNpcs,
    visit: &mut Visit,
) -> io::Result<Vec<Vec<u8>>> {
    let now = Instant::now();
    if visit
        .work_objects
        .pending_teleport
        .as_ref()
        .is_some_and(|pending| pending.deadline <= now)
    {
        let pending = visit.work_objects.pending_teleport.take().unwrap();
        return visit.teleport_to(pending.zone_id, pending.xyz, pending.heading);
    }
    if visit
        .work_objects
        .active
        .as_ref()
        .is_none_or(|active| active.deadline > now)
    {
        return Ok(Vec::new());
    }
    let Some(active) = visit.work_objects.active.take() else {
        return Ok(Vec::new());
    };
    let (zone, xyz) = visit.location();
    let user = visit.game_id();
    let Some(index) = visit
        .work_objects
        .visible
        .iter()
        .position(|w| w.game_id == active.game_id)
    else {
        return Ok(Vec::new());
    };
    let (template, position) = {
        let work = &mut visit.work_objects.visible[index];
        work.in_use = false;
        (work.template.clone(), work.position)
    };
    let can_finish = visit.vitals().hp > 0 && in_range(zone, xyz, position);
    let mut frames = vec![
        S_PREPARE_DONE_WORKOBJECT {
            User: user,
            WorkObject: active.game_id,
            Success: can_finish,
        }
        .encode()?,
    ];
    if template.social_motion_id > 0 {
        frames.push(S_SOCIAL_CANCEL { Target: user }.encode()?);
    }
    if can_finish {
        if template.end_script_id > 0 {
            frames.push(
                S_START_ACTION_SCRIPT {
                    GameId: active.game_id,
                    ScriptId: template.end_script_id,
                    ..Default::default()
                }
                .encode()?,
            );
        }
        let owner = visit.character().Id;
        let rules = catalog.clone();
        let work_id = template.template_id;
        let quest_id = template.quest_id;
        let grant_items = template.grant_items.clone();
        let dest = template.destination;
        let heading = template.teleport_heading.unwrap_or(visit.heading());
        let (changed, inventory_changed, travelled) = with_database(db.clone(), move |store| {
            let rows = store.quest_journal(owner).map_err(io::Error::other)?;
            let mut changed = false;
            let mut inv_changed = false;
            let mut travelled = false;
            for row in rows
                .into_iter()
                .filter(|r| r.id == quest_id && !r.completed && r.step > 0)
            {
                let Some(quest) = rules.quest(row.id) else {
                    continue;
                };
                let Some(task) = quest.task(row.step) else {
                    continue;
                };
                let credits = task.work_object_credits(work_id);
                if credits.is_empty() {
                    continue;
                }
                let next_task = task
                    .next_id
                    .and_then(|id| (id > task.id).then(|| quest.task(id)).flatten());
                let (next_step, next_count) = next_task
                    .map(|t| (t.id, t.target_count().unwrap_or(0)))
                    .unwrap_or((0, 0));
                let complete = next_task.is_none() && (quest.auto_complete || dest.is_some());
                let items: Vec<QuestItemChange> = grant_items
                    .iter()
                    .filter(|i| i.item_id != 0 && i.amount > 0)
                    .map(|i| QuestItemChange {
                        item: i.item_id,
                        amount: i.amount,
                        restore_missing: false,
                    })
                    .collect();
                let travel = dest.map(|d| QuestTravel {
                    zone: d.zone_id,
                    xyz: [d.x, d.y, d.z],
                    heading,
                });
                let transition = QuestTransition {
                    next_step,
                    next_target_count: next_count,
                    complete,
                    effects: QuestEffects {
                        items,
                        travel,
                        ..Default::default()
                    },
                };
                if let Some(saved) = store
                    .record_objectives(owner, row.id, task.id, &credits, &transition)
                    .map_err(io::Error::other)?
                {
                    changed = true;
                    inv_changed |= saved.step != task.id && !transition.effects.items.is_empty();
                    travelled |= saved.step != task.id && dest.is_some();
                }
            }
            Ok((changed, inv_changed, travelled))
        })
        .await?;
        if inventory_changed {
            frames.extend(inventory::initial(db.clone(), catalog.clone(), visit).await?);
        }
        if changed {
            frames.extend(apply_outcome(&catalog, npcs, visit, &template, position)?);
            let reason = match (dest, template.teleport_heading, travelled) {
                (Some(_), None, true) => Some(TravelReason::RetainedHeading),
                (None, _, _) if template.teleport_id > 0 => Some(TravelReason::MissingDestination),
                _ => None,
            };
            if let Some(reason) = reason {
                visit.fallback_usage.record(Fallback::WorkObjectTeleport {
                    quest_id: template.quest_id,
                    work_object_id: work_id,
                    teleport_id: template.teleport_id,
                    reason,
                });
            }
            frames.extend(journal::refresh(db.clone(), catalog.clone(), visit).await?);
            frames.extend(dialog::refresh_markers(db.clone(), catalog.clone(), visit).await?);
            if travelled && let Some(dest) = dest {
                if template.departure_script_id > 0 {
                    frames.push(
                        S_START_ACTION_SCRIPT {
                            GameId: visit.game_id(),
                            ScriptId: template.departure_script_id,
                            ..Default::default()
                        }
                        .encode()?,
                    );
                    // Sync work objects immediately so the interaction marker disappears while
                    // the departure script plays its fade-out and red system message.
                    frames.extend(sync(db, catalog, visit).await?);
                    visit.work_objects.pending_teleport = Some(PendingWorkTeleport {
                        deadline: Instant::now()
                            + departure_script_delay(template.departure_script_id),
                        zone_id: dest.zone_id,
                        xyz: [dest.x, dest.y, dest.z],
                        heading,
                    });
                    return Ok(frames);
                }
                frames.extend(visit.teleport_to(
                    dest.zone_id,
                    [dest.x, dest.y, dest.z],
                    heading,
                )?);
                return Ok(frames);
            }
            frames.extend(sync(db, catalog, visit).await?);
        }
    }
    if visit
        .work_objects
        .visible
        .iter()
        .any(|w| w.game_id == active.game_id && w.available)
    {
        frames.push(
            S_SET_WORKOBJECT {
                GameId: active.game_id,
                State: WORK_READY,
            }
            .encode()?,
        );
    }
    Ok(frames)
}

fn select_outcome(outcomes: &[WorkOutcome], mut roll: f32) -> Option<&WorkOutcome> {
    let total = outcomes.iter().try_fold(0.0, |sum, outcome| {
        let weight = outcome.probability;
        (weight > 0.0 && weight <= 1.0).then_some(sum + weight)
    })?;
    if total > 1.00001 {
        return None;
    }
    outcomes.iter().find(|outcome| {
        roll -= outcome.probability;
        roll < 0.0
    })
}

fn apply_outcome(
    catalog: &RuntimeCatalog,
    npcs: &WorldNpcs,
    visit: &mut Visit,
    template: &QuestWorkObject,
    position: QuestPosition,
) -> io::Result<Vec<Vec<u8>>> {
    if template.outcomes.is_empty() {
        return Ok(Vec::new());
    }
    let origin = [position.x, position.y, position.z];
    let space = visit.world_space();
    let mut registry = npcs.lock();
    let roll = getrandom::u32().map_or_else(
        |_| registry.unit_roll(),
        |bits| (bits >> 8) as f32 / 16_777_216.0,
    );
    let Some(outcome) = select_outcome(&template.outcomes, roll) else {
        return Ok(Vec::new());
    };
    let added = registry.spawn_work(
        space,
        catalog,
        (template.template_id, origin),
        visit.heading(),
        &outcome.spawns,
    );
    drop(registry);
    if added {
        visit.notify_work_peers(|_| Some(WorkEvent::RefreshNpcs));
    }
    let mut frames = Vec::new();
    for abnormality in &outcome.abnormalities {
        let radius = abnormality.radius;
        let Some(duration_ms) = catalog
            .abnormality_duration(abnormality.id)
            .filter(|_| radius.is_finite() && radius > 0.0)
        else {
            continue;
        };
        let id = abnormality.id;
        if visit.vitals().hp > 0 && dist_sq_2d(visit.location().1, origin) <= radius * radius {
            frames.extend(visit.apply_abnormality(id, duration_ms)?);
        }
        visit.notify_work_peers(|peer| {
            (peer.hp > 0 && dist_sq_2d([peer.x, peer.y, peer.z], origin) <= radius * radius)
                .then_some(WorkEvent::Abnormality {
                    origin,
                    radius,
                    id,
                    duration_ms,
                })
        });
    }
    Ok(frames)
}

fn in_range(zone: i32, xyz: [f32; 3], pos: QuestPosition) -> bool {
    if zone != pos.zone_id {
        return false;
    }
    let dx = xyz[0] - pos.x;
    let dy = xyz[1] - pos.y;
    let dz = xyz[2] - pos.z;
    dx * dx + dy * dy + dz * dz <= WORK_RANGE_SQ
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn work_outcome_weights_leave_unassigned_probability() {
        let outcomes = [0.25, 0.5].map(|probability| WorkOutcome {
            probability,
            spawns: Vec::new(),
            abnormalities: Vec::new(),
        });
        assert_eq!(select_outcome(&outcomes, 0.0).unwrap().probability, 0.25);
        assert_eq!(select_outcome(&outcomes, 0.25).unwrap().probability, 0.5);
        assert!(select_outcome(&outcomes, 0.75).is_none());
    }
}
