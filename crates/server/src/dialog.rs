// SPDX-License-Identifier: AGPL-3.0-only
use crate::quests::effects::task_item_changes;

use std::{collections::HashMap, io, sync::Arc};

use tera_database::{CharacterProgression, QuestEffects, QuestItemChange, QuestStart, SavedQuest};
use tera_datacenter::{
    BRANCH, GATHER_DELIVER, HUNT_DELIVER, JournalQuest, QuestActorService, QuestNpc, QuestReward,
    RuntimeCatalog,
};
use tera_protocol::{opcode, packets::*, wire::Packet};

use crate::{
    actors, inventory, merchant,
    npcs::{WorldNpcs, WorldSpace},
    persistence::{Database, with_database},
    progression::calculate_progression,
    quests::{self, journal},
    social::system_chat,
    territory, work_objects,
    world::Visit,
};

const AVAILABLE_QUEST_MARKER: i16 = 21;
const ACTIVE_QUEST_MARKER: i16 = 19;
const TURN_IN_QUEST_MARKER: i16 = 4;
const AVAILABLE_MISSION_MARKER: i16 = 13;
const ACTIVE_MISSION_MARKER: i16 = 11;
const TURN_IN_MISSION_MARKER: i16 = 2;

#[derive(Default)]
pub struct Dialogs {
    actors: Vec<DialogActor>,
    visible_markers: HashMap<u64, i16>,
    active: Option<Dialog>,
    next_id: u32,
}

#[derive(Clone, Copy)]
enum ActorSource {
    Storefront(usize),
    QuestActor(usize),
    WorldNpc { zone: i32, xyz: [f32; 3] },
}

struct DialogActor {
    game_id: u64,
    npc: QuestNpc,
    source: ActorSource,
}

#[derive(Clone, Copy)]
enum Choice {
    Shop(usize),
    Banker,
    SkillTrainer,
    ViewOffer(i32),
    Accept(i32),
    TurnIn(i32),
    Branch { quest: i32, step: i32, next: i32 },
}

struct Dialog {
    actor: u64,
    npc: QuestNpc,
    source: ActorSource,
    choices: Vec<Choice>,
    id: u32,
}

struct ContactProgress {
    changed: bool,
    inventory: bool,
    gained_exp: i64,
    progression: Option<CharacterProgression>,
}

struct QuestSnapshot {
    rows: Vec<tera_database::SavedQuest>,
    progression: CharacterProgression,
}

impl Dialogs {
    pub fn refresh_world_locations(&mut self, npcs: &WorldNpcs, space: WorldSpace) {
        let registry = npcs.lock().unwrap();
        for actor in &mut self.actors {
            if let ActorSource::WorldNpc { xyz, .. } = &mut actor.source
                && let Some(location) = registry.npc_position(space, actor.game_id)
            {
                *xyz = location;
                if let Some(dialog) = &mut self.active
                    && dialog.actor == actor.game_id
                {
                    dialog.source = actor.source;
                }
            }
        }
    }

    pub fn spawn_actors(
        &mut self,
        catalog: &RuntimeCatalog,
        zone: i32,
        rows: &[SavedQuest],
    ) -> io::Result<Vec<Vec<u8>>> {
        self.actors.clear();
        self.visible_markers.clear();
        let mut pending = Vec::new();
        for (index, storefront) in catalog.storefronts().iter().enumerate() {
            if storefront.zone_id != zone {
                continue;
            }
            if let Some(template) = storefront.npc {
                let mut packet = actors::spawn(template, storefront.position);
                packet.NpcName = storefront.name.clone();
                let npc = QuestNpc {
                    hunting_zone_id: template.hunting_zone_id,
                    template_id: template.template_id,
                };
                self.actors.push(DialogActor {
                    game_id: packet.GameId,
                    npc,
                    source: ActorSource::Storefront(index),
                });
                pending.push((npc, packet));
            }
        }
        for (index, actor) in catalog.quest_actors(zone) {
            let xyz = actor.xyz();
            let mut packet = actors::spawn(actor.template, xyz);
            packet.NpcName = actor.name.clone();
            let npc = QuestNpc {
                hunting_zone_id: actor.template.hunting_zone_id,
                template_id: actor.template.template_id,
            };
            self.actors.push(DialogActor {
                game_id: packet.GameId,
                npc,
                source: ActorSource::QuestActor(index),
            });
            pending.push((npc, packet));
        }
        let markers = compute_markers(catalog, &self.actors, rows);
        let mut frames = Vec::new();
        let mut villagers = Vec::new();
        for (npc, mut packet) in pending {
            let marker = markers.get(&npc).copied().unwrap_or(0);
            packet.QuestInfo = marker;
            let game_id = packet.GameId;
            let (x, y, z) = (packet.X, packet.Y, packet.Z);
            frames.push(packet.encode()?);
            if marker != 0 {
                self.visible_markers.insert(game_id, marker);
                frames.push(
                    S_QUEST_VILLAGER_INFO {
                        GameId: game_id,
                        Marker: i32::from(marker),
                        Update: true,
                    }
                    .encode()?,
                );
                villagers.push(WorldQuestVillagerEntry {
                    Template: npc.template_id as i32,
                    HuntingZone: i32::from(npc.hunting_zone_id),
                    X: x,
                    Y: y,
                    Z: z,
                    Zone: zone,
                    ..Default::default()
                });
            }
        }
        if !villagers.is_empty() {
            frames.push(S_WORLD_QUEST_VILLAGER_INFO { Npcs: villagers }.encode()?);
        }
        Ok(frames)
    }

    pub fn reconcile_markers(
        &mut self,
        catalog: &RuntimeCatalog,
        rows: &[SavedQuest],
    ) -> io::Result<Vec<Vec<u8>>> {
        let markers = compute_markers(catalog, &self.actors, rows);
        let mut frames = Vec::new();
        let mut any_changed = false;
        let mut world_villagers = Vec::new();
        for actor in &self.actors {
            let marker = markers.get(&actor.npc).copied().unwrap_or(0);
            if marker != 0
                && let ActorSource::WorldNpc { zone, xyz } = actor.source
            {
                world_villagers.push(WorldQuestVillagerEntry {
                    Template: actor.npc.template_id as i32,
                    HuntingZone: i32::from(actor.npc.hunting_zone_id),
                    X: xyz[0],
                    Y: xyz[1],
                    Z: xyz[2],
                    Zone: zone,
                    ..Default::default()
                });
            }
            let previous = self
                .visible_markers
                .get(&actor.game_id)
                .copied()
                .unwrap_or(0);
            if previous == marker {
                continue;
            }
            any_changed = true;
            if marker == 0 {
                self.visible_markers.remove(&actor.game_id);
            } else {
                self.visible_markers.insert(actor.game_id, marker);
            }
            frames.push(
                S_QUEST_VILLAGER_INFO {
                    GameId: actor.game_id,
                    Marker: i32::from(marker),
                    Update: true,
                }
                .encode()?,
            );
        }
        if any_changed
            && self
                .actors
                .iter()
                .any(|a| matches!(a.source, ActorSource::WorldNpc { .. }))
        {
            frames.push(S_CLEAR_WORLD_QUEST_VILLAGER_INFO::default().encode()?);
            if !world_villagers.is_empty() {
                frames.push(
                    S_WORLD_QUEST_VILLAGER_INFO {
                        Npcs: world_villagers,
                    }
                    .encode()?,
                );
            }
        }
        Ok(frames)
    }

    fn source_in_range(
        catalog: &RuntimeCatalog,
        source: ActorSource,
        zone: i32,
        xyz: [f32; 3],
    ) -> bool {
        match source {
            ActorSource::Storefront(index) => catalog
                .storefronts()
                .get(index)
                .is_some_and(|storefront| storefront.in_range(zone, xyz)),
            ActorSource::QuestActor(index) => catalog.quest_actor(index).is_some_and(|actor| {
                if actor.zone_id() != zone {
                    return false;
                }
                let delta = actor
                    .xyz()
                    .into_iter()
                    .zip(xyz)
                    .map(|(a, b)| (a - b).powi(2))
                    .sum::<f32>();
                delta <= actor.radius().powi(2)
            }),
            ActorSource::WorldNpc {
                zone: npc_zone,
                xyz: npc_xyz,
            } => {
                if npc_zone != zone {
                    return false;
                }
                let delta = npc_xyz
                    .into_iter()
                    .zip(xyz)
                    .map(|(a, b)| (a - b).powi(2))
                    .sum::<f32>();
                delta <= 350.0 * 350.0
            }
        }
    }

    fn close(&mut self, user: u64) -> io::Result<Vec<Vec<u8>>> {
        self.active
            .take()
            .map(|_| {
                S_DIALOG_CLOSE {
                    Target: user,
                    ..Default::default()
                }
                .encode()
                .map(|frame| vec![frame])
            })
            .unwrap_or_else(|| Ok(Vec::new()))
    }

    pub fn on_movement(
        &mut self,
        catalog: &RuntimeCatalog,
        user: u64,
        (zone, xyz): (i32, [f32; 3]),
    ) -> io::Result<Vec<Vec<u8>>> {
        if self
            .active
            .as_ref()
            .is_some_and(|dialog| !Self::source_in_range(catalog, dialog.source, zone, xyz))
        {
            return self.close(user);
        }
        Ok(Vec::new())
    }
}

pub async fn sync_world_npcs(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    npcs: WorldNpcs,
    visit: &mut Visit,
) -> io::Result<Vec<Vec<u8>>> {
    if !has_world_npcs(&catalog, &npcs, visit) {
        return Ok(Vec::new());
    }
    let rows = quests::load_journal(db, visit.character().Id).await?;
    sync_world_npcs_with(&catalog, &npcs, visit, &rows)
}

/// Whether the player's zone can show world NPCs at all, so an empty zone skips the journal read.
fn has_world_npcs(catalog: &RuntimeCatalog, npcs: &WorldNpcs, visit: &Visit) -> bool {
    let zone = visit.location().0;
    !catalog.combat.spawns(zone).is_empty()
        || catalog.encounter_stages(zone).next().is_some()
        || !visit.visible_npcs.is_empty()
        || npcs.lock().unwrap().has_work_npcs(visit.world_space())
}

/// [`sync_world_npcs`] against a journal the caller already read.
pub fn sync_world_npcs_with(
    catalog: &RuntimeCatalog,
    npcs: &WorldNpcs,
    visit: &mut Visit,
    rows: &[SavedQuest],
) -> io::Result<Vec<Vec<u8>>> {
    if !has_world_npcs(catalog, npcs, visit) {
        return Ok(Vec::new());
    }
    let (zone, origin) = visit.location();
    let space = visit.world_space();
    let known: HashMap<i32, &SavedQuest> = rows.iter().map(|row| (row.id, row)).collect();
    let visibility =
        npcs.lock()
            .unwrap()
            .spawn_near(space, catalog, origin, &mut visit.visible_npcs, &known);
    visit.encounter_deadline = visibility.next_encounter_spawn;
    visit.revoke_hidden_npcs();
    let (newly_visible, despawned) = (visibility.spawned, visibility.despawned);
    let mut frames = Vec::with_capacity(newly_visible.len() + despawned.len());
    for (game_id, [x, y, z]) in despawned {
        visit
            .dialogs
            .actors
            .retain(|actor| actor.game_id != game_id);
        visit.dialogs.visible_markers.remove(&game_id);
        frames.push(
            S_DESPAWN_NPC {
                GameId: game_id,
                X: x,
                Y: y,
                Z: z,
                Type: 1,
                ..Default::default()
            }
            .encode()?,
        );
    }
    if newly_visible.is_empty() {
        return Ok(frames);
    }
    for entry in &newly_visible {
        if (entry.is_villager || catalog.quests_for_npc(entry.npc).next().is_some())
            && !visit
                .dialogs
                .actors
                .iter()
                .any(|actor| actor.game_id == entry.game_id)
        {
            visit.dialogs.actors.push(DialogActor {
                game_id: entry.game_id,
                npc: entry.npc,
                source: ActorSource::WorldNpc {
                    zone,
                    xyz: entry.xyz,
                },
            });
        }
    }
    let markers = compute_markers(catalog, &visit.dialogs.actors, rows);
    let mut villagers = Vec::new();
    for mut entry in newly_visible {
        let marker = markers.get(&entry.npc).copied().unwrap_or(0);
        entry.packet.QuestInfo = marker;
        let (x, y, z) = (entry.packet.X, entry.packet.Y, entry.packet.Z);
        frames.push(entry.packet.encode()?);
        if marker != 0 {
            visit.dialogs.visible_markers.insert(entry.game_id, marker);
            frames.push(
                S_QUEST_VILLAGER_INFO {
                    GameId: entry.game_id,
                    Marker: i32::from(marker),
                    Update: true,
                }
                .encode()?,
            );
            villagers.push(WorldQuestVillagerEntry {
                Template: entry.npc.template_id as i32,
                HuntingZone: i32::from(entry.npc.hunting_zone_id),
                X: x,
                Y: y,
                Z: z,
                Zone: zone,
                ..Default::default()
            });
        }
    }
    if !villagers.is_empty() {
        frames.push(S_WORLD_QUEST_VILLAGER_INFO { Npcs: villagers }.encode()?);
    }
    Ok(frames)
}

pub async fn refresh_markers(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
) -> io::Result<Vec<Vec<u8>>> {
    let rows = quests::load_journal(db, visit.character().Id).await?;
    visit.dialogs.reconcile_markers(&catalog, &rows)
}

fn compute_markers(
    catalog: &RuntimeCatalog,
    actors: &[DialogActor],
    rows: &[SavedQuest],
) -> HashMap<QuestNpc, i16> {
    let existing: HashMap<_, _> = rows.iter().map(|row| (row.id, row)).collect();
    let mut markers = HashMap::new();
    let mut add = |npc: QuestNpc, marker: i16| {
        markers
            .entry(npc)
            .and_modify(|current: &mut i16| {
                if marker < *current {
                    *current = marker;
                }
            })
            .or_insert(marker);
    };
    for row in rows.iter().filter(|row| !row.completed) {
        let Some(quest) = catalog.quest(row.id) else {
            continue;
        };
        if row.step == 0 {
            if let Some(turn_in) = quest.turn_in_npc_at(row.terminal_task.unwrap_or(0)) {
                add(
                    turn_in,
                    if quest.is_mission {
                        TURN_IN_MISSION_MARKER
                    } else {
                        TURN_IN_QUEST_MARKER
                    },
                );
            }
        } else if let Some(task) = quest.task(row.step) {
            let marker = if quest.is_mission {
                ACTIVE_MISSION_MARKER
            } else {
                ACTIVE_QUEST_MARKER
            };
            match task.kind() {
                1 | 4 | 7 | BRANCH => {
                    for target in task.target_npcs() {
                        add(target, marker);
                    }
                }
                HUNT_DELIVER | GATHER_DELIVER => {
                    if let Some(npc) = task.delivery_npc()
                        && row.progress >= task.collect_target()
                    {
                        add(npc, marker);
                    }
                }
                _ => {}
            }
        }
    }
    for actor in actors {
        for quest in catalog.quests_for_npc(actor.npc) {
            if can_offer(quest, &existing) {
                add(
                    actor.npc,
                    if quest.is_mission {
                        AVAILABLE_MISSION_MARKER
                    } else {
                        AVAILABLE_QUEST_MARKER
                    },
                );
            }
        }
    }
    markers
}

pub async fn dispatch(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
    code: u16,
    packet: &[u8],
) -> io::Result<Vec<Vec<u8>>> {
    let user = visit.game_id();
    if visit.vitals().hp <= 0 {
        return visit.dialogs.close(user);
    }
    let (zone, xyz) = visit.location();
    if code == opcode::C_COMPLETE_QUEST {
        let request = C_COMPLETE_QUEST::decode(packet)?;
        let quest_id = i32::try_from(request.QuestId).map_err(|_| tera_protocol::invalid())?;
        let Some(quest) = catalog.quest(quest_id) else {
            return Ok(Vec::new());
        };
        let rows = snapshot(db.clone(), visit.character().Id).await?.rows;
        let Some(row) = rows.iter().find(|row| row.id == quest_id && !row.completed) else {
            return Ok(Vec::new());
        };
        let contact = quest.turn_in_npc_at(row.terminal_task.unwrap_or(row.step));
        if contact.is_some_and(|contact| {
            !visit.dialogs.actors.iter().any(|actor| {
                actor.npc == contact && Dialogs::source_in_range(&catalog, actor.source, zone, xyz)
            })
        }) {
            return Ok(Vec::new());
        }
        return complete_quest(db, catalog, visit, quest_id, contact).await;
    }
    if code == opcode::C_NPC_CONTACT && packet.len() == 12 {
        let actor_id = C_NPC_CONTACT::decode(packet)?.GameId;
        visit.dialogs.active = None;
        let Some((source, contact)) = visit
            .dialogs
            .actors
            .iter()
            .find(|actor| actor.game_id == actor_id)
            .map(|actor| (actor.source, actor.npc))
        else {
            return Ok(Vec::new());
        };
        if !Dialogs::source_in_range(&catalog, source, zone, xyz) {
            return Ok(Vec::new());
        }
        if let Some(work_frames) = work_objects::prepare_visual_npc(visit, contact)? {
            return Ok(work_frames);
        }
        let before = snapshot(db.clone(), visit.character().Id).await?;
        let story = before.rows.iter().find_map(|row| {
            (!row.completed)
                .then(|| catalog.quest(row.id))
                .flatten()
                .and_then(|quest| {
                    quest
                        .story_dialog(row.terminal_task.unwrap_or(row.step), contact)
                        .map(|task| (quest.quest_id, task.id, task.dialog_text_id()))
                })
        });
        let mut frames =
            credit_contact_objectives(db.clone(), catalog.clone(), visit, contact, None).await?;
        let snapshot = snapshot(db.clone(), visit.character().Id).await?;
        frames.extend(visit.dialogs.reconcile_markers(&catalog, &snapshot.rows)?);
        let (mut choices, mut buttons) = build_choices(&catalog, contact, &snapshot.rows);
        if let ActorSource::Storefront(index) = source
            && choices.len() < 5
        {
            choices.push(Choice::Shop(index));
            buttons.push(button("Open Shop", choices.len() as u32, 1));
        }
        for service in source_services(&catalog, source) {
            let (choice, label) = match service {
                QuestActorService::Banker => (Choice::Banker, "Open Bank"),
                QuestActorService::SkillTrainer => (Choice::SkillTrainer, "Tactics & Skills"),
            };
            if choices.len() >= 5 {
                break;
            }
            choices.push(choice);
            buttons.push(button(label, choices.len() as u32, 1));
        }

        let mut dialog_type = 0;
        let mut key1 = contact.template_id;
        let mut key2 = u32::from(contact.hunting_zone_id);
        let mut task_id = 0;
        let mut text_id = source_dialog_text_id(&catalog, source);
        if let Some((quest_id, id, dialogue)) = story {
            dialog_type = 3;
            key1 = quest_id as u32;
            key2 = 0;
            text_id = dialogue;
            task_id = id as u32;
        }
        let close_text = if dialog_type == 3 && choices.is_empty() {
            "Continue"
        } else {
            "Goodbye"
        };
        buttons.push(button(close_text, choices.len() as u32 + 1, 1));
        let reward_quest = choices.iter().find_map(|choice| match choice {
            Choice::TurnIn(id) => catalog
                .quest(*id)
                .zip(snapshot.rows.iter().find(|row| row.id == *id)),
            _ => None,
        });
        let rewards = reward_quest
            .map(|(quest, row)| {
                dialog_reward(
                    quest,
                    row.terminal_task.unwrap_or(row.step),
                    visit.character().Class,
                    snapshot.progression.level,
                )
            })
            .into_iter()
            .collect();
        visit.dialogs.next_id = visit.dialogs.next_id.wrapping_add(1).max(1);
        let dialog_id = visit.dialogs.next_id;
        visit.dialogs.active = Some(Dialog {
            actor: actor_id,
            npc: contact,
            source,
            choices,
            id: dialog_id,
        });
        frames.push(
            S_DIALOG {
                Buttons: buttons,
                QuestRewards: rewards,
                GameId: actor_id,
                Type: dialog_type,
                Key1: key1,
                Key2: key2,
                QuestTaskId: task_id,
                TextId: text_id,
                Id: dialog_id,
                ..Default::default()
            }
            .encode()?,
        );
        return Ok(frames);
    }

    if code == opcode::C_DIALOG && packet.len() == 28 {
        let request = C_DIALOG::decode(packet)?;
        let Some(current) = visit.dialogs.active.as_ref() else {
            return Ok(Vec::new());
        };
        if request.Id != current.id
            || request.Index == 0
            || request.Index as usize > current.choices.len() + 1
            || !visit
                .dialogs
                .actors
                .iter()
                .any(|actor| actor.game_id == current.actor && actor.npc == current.npc)
            || !Dialogs::source_in_range(&catalog, current.source, zone, xyz)
        {
            return Ok(Vec::new());
        }
        let Some(dialog) = visit.dialogs.active.take() else {
            return Ok(Vec::new());
        };
        let mut frames = Vec::new();
        if (request.Index as usize) <= dialog.choices.len() {
            match dialog.choices[request.Index as usize - 1] {
                Choice::Shop(index) => {
                    if let Some(storefront) = catalog.storefronts().get(index) {
                        frames.extend(merchant::open(storefront, visit)?);
                    }
                }
                Choice::Banker => {
                    frames.extend(
                        inventory::open_warehouse_dialog(db.clone(), catalog.clone(), visit)
                            .await?,
                    );
                }
                Choice::SkillTrainer => {
                    frames.extend(journal::skills(db.clone(), catalog.clone(), visit).await?);
                }
                Choice::ViewOffer(quest_id) => {
                    if let Some(quest) = catalog.quest(quest_id) {
                        let title = safe_title(&quest.title, quest_id);
                        visit.dialogs.next_id = visit.dialogs.next_id.wrapping_add(1).max(1);
                        let id = visit.dialogs.next_id;
                        let packet = S_DIALOG {
                            Buttons: vec![
                                button(&format!("Accept {title}"), 1, 2),
                                button("Goodbye", 2, 1),
                            ],
                            QuestRewards: vec![dialog_reward(
                                quest,
                                0,
                                visit.character().Class,
                                visit.character().Level,
                            )],
                            GameId: dialog.actor,
                            Type: 2,
                            Key1: quest_id as u32,
                            TextId: quest.offer_text_id,
                            Id: id,
                            ..Default::default()
                        };
                        visit.dialogs.active = Some(Dialog {
                            id,
                            choices: vec![Choice::Accept(quest_id)],
                            ..dialog
                        });
                        return Ok(vec![packet.encode()?]);
                    }
                }
                Choice::Accept(quest_id) => {
                    if accept_quest(db.clone(), &catalog, visit, quest_id, Some(dialog.npc)).await?
                    {
                        frames.extend(journal::refresh(db.clone(), catalog.clone(), visit).await?);
                        let changes =
                            territory::apply(db.clone(), catalog.clone(), visit, None).await?;
                        if changes.journal {
                            frames.extend(
                                journal::refresh(db.clone(), catalog.clone(), visit).await?,
                            );
                        }
                        if changes.inventory {
                            frames.extend(
                                inventory::initial(db.clone(), catalog.clone(), visit).await?,
                            );
                        }
                        frames.extend(refresh_markers(db.clone(), catalog.clone(), visit).await?);
                    }
                }
                Choice::TurnIn(quest_id) => {
                    frames.extend(
                        complete_quest(
                            db.clone(),
                            catalog.clone(),
                            visit,
                            quest_id,
                            Some(dialog.npc),
                        )
                        .await?,
                    );
                }
                Choice::Branch { quest, step, next } => {
                    frames.extend(
                        credit_contact_objectives(
                            db.clone(),
                            catalog.clone(),
                            visit,
                            dialog.npc,
                            Some((quest, step, next)),
                        )
                        .await?,
                    );
                    frames.extend(refresh_markers(db, catalog, visit).await?);
                }
            }
        }
        frames.push(
            S_DIALOG_CLOSE {
                Target: user,
                ..Default::default()
            }
            .encode()?,
        );
        return Ok(frames);
    }
    Ok(Vec::new())
}

async fn snapshot(db: Database, owner: i32) -> io::Result<QuestSnapshot> {
    with_database(db, move |db| {
        let rows = db.quest_journal(owner).map_err(io::Error::other)?;
        let progression = db
            .progression(owner)
            .map_err(io::Error::other)?
            .ok_or_else(|| {
                io::Error::new(io::ErrorKind::NotFound, "character progression missing")
            })?;
        Ok(QuestSnapshot { rows, progression })
    })
    .await
}

fn build_choices(
    catalog: &RuntimeCatalog,
    contact: QuestNpc,
    rows: &[tera_database::SavedQuest],
) -> (Vec<Choice>, Vec<DialogButtonEntry>) {
    let existing: std::collections::HashMap<_, _> = rows.iter().map(|row| (row.id, row)).collect();
    let mut choices = Vec::new();
    let mut buttons = Vec::new();
    for row in rows.iter().filter(|row| !row.completed && row.step > 0) {
        let Some(quest) = catalog.quest(row.id) else {
            continue;
        };
        let Some(task) = quest.task(row.step) else {
            continue;
        };
        if task.branch_auto || task.branch_npc() != Some(contact) {
            continue;
        }
        for (index, option) in task.branches.iter().enumerate() {
            let label = option
                .label
                .as_deref()
                .filter(|text| !text.trim().is_empty())
                .map_or_else(
                    || format!("{}: Option {}", safe_title(&quest.title, row.id), index + 1),
                    |text| safe_title(text, row.id),
                );
            choices.push(Choice::Branch {
                quest: row.id,
                step: row.step,
                next: option.next_id,
            });
            buttons.push(button(&label, choices.len() as u32, 2));
        }
    }
    for row in rows.iter().filter(|row| !row.completed) {
        if catalog.quest(row.id).is_some_and(|quest| {
            quest.turn_in_npc_at(row.terminal_task.unwrap_or(row.step)) == Some(contact)
                && (row.step == 0 || quest.terminal_delivery(row.step).is_some())
        }) && choices.len() < 5
        {
            choices.push(Choice::TurnIn(row.id));
            let title = catalog.quest(row.id).map_or_else(
                || format!("Quest {}", row.id),
                |quest| safe_title(&quest.title, row.id),
            );
            buttons.push(button(
                &format!("Complete {title}"),
                choices.len() as u32,
                2,
            ));
        }
    }
    for quest in catalog.quests_for_npc(contact) {
        if choices.len() >= 5 || !can_offer(quest, &existing) {
            continue;
        }
        let title = safe_title(&quest.title, quest.quest_id);
        let label = if quest.offer_text_id > 0 {
            choices.push(Choice::ViewOffer(quest.quest_id));
            title
        } else {
            choices.push(Choice::Accept(quest.quest_id));
            format!("Accept {title}")
        };
        buttons.push(button(&label, choices.len() as u32, 2));
    }
    (choices, buttons)
}

fn can_offer(
    quest: &JournalQuest,
    existing: &std::collections::HashMap<i32, &tera_database::SavedQuest>,
) -> bool {
    !existing.contains_key(&quest.quest_id)
        && quest.has_supported_task()
        && quest
            .prerequisites()
            .all(|id| existing.get(&id).is_some_and(|row| row.completed))
}

fn safe_title(title: &str, quest_id: i32) -> String {
    let title = title.trim();
    if title.is_empty() {
        return format!("Quest {quest_id}");
    }
    title
        .chars()
        .map(|character| match character {
            '#' | '\t' | '\r' | '\n' => ' ',
            _ => character,
        })
        .collect()
}

fn button(label: &str, index: u32, kind: u32) -> DialogButtonEntry {
    DialogButtonEntry {
        Text: label.into(),
        Id: index,
        Index: index,
        Type: kind,
        ..Default::default()
    }
}

fn source_dialog_text_id(catalog: &RuntimeCatalog, source: ActorSource) -> u32 {
    match source {
        ActorSource::Storefront(index) => catalog
            .storefronts()
            .get(index)
            .map_or(0, |storefront| storefront.dialogue_text_id()),
        ActorSource::QuestActor(index) => catalog
            .quest_actor(index)
            .map_or(0, |actor| actor.dialogue_text_id()),
        ActorSource::WorldNpc { .. } => 1,
    }
}

fn source_services(catalog: &RuntimeCatalog, source: ActorSource) -> Vec<QuestActorService> {
    match source {
        ActorSource::Storefront(_) | ActorSource::WorldNpc { .. } => Vec::new(),
        ActorSource::QuestActor(index) => catalog
            .quest_actor(index)
            .map_or_else(Vec::new, |actor| actor.services().to_vec()),
    }
}

fn dialog_reward(quest: &JournalQuest, ending: i32, class: i32, level: i32) -> DialogRewardEntry {
    let fallback;
    let reward = match quest.final_reward_at(ending) {
        Some(reward) => reward,
        None if quest.rewards.is_empty() => {
            fallback = QuestReward {
                exp: 350 + i64::from(level) * 150,
                money: 500 + i64::from(level) * 100,
                items: Vec::new(),
            };
            &fallback
        }
        None => {
            fallback = QuestReward {
                exp: 0,
                money: 0,
                items: Vec::new(),
            };
            &fallback
        }
    };
    DialogRewardEntry {
        Items: reward
            .items
            .iter()
            .filter(|item| {
                item.character_class
                    .is_none_or(|required| required == class)
            })
            .map(|item| DialogRewardItem {
                Id: item.item_id,
                Amount: item.amount,
            })
            .collect(),
        Exp: reward.exp.max(0) as u64,
        Money: reward.money.max(0) as u64,
        ..Default::default()
    }
}

/// Accepts a quest from its start NPC, or from a share when `contact` is `None`.
pub(crate) async fn accept_quest(
    db: Database,
    catalog: &RuntimeCatalog,
    visit: &Visit,
    quest_id: i32,
    contact: Option<QuestNpc>,
) -> io::Result<bool> {
    let Some(quest) = catalog
        .quest(quest_id)
        .filter(|quest| contact.is_none_or(|contact| quest.start_npc == Some(contact)))
    else {
        return Ok(false);
    };
    let Some(task) = quest.first_task() else {
        return Ok(false);
    };
    let Some(target_count) = task.target_count() else {
        return Ok(false);
    };
    if !quest.has_supported_task() {
        return Ok(false);
    }
    let task_id = task.id;
    let prerequisites: Vec<_> = quest.prerequisites().collect();
    let owner = visit.character().Id;
    with_database(db, move |db| {
        let rows = db.quest_journal(owner).map_err(io::Error::other)?;
        let existing: std::collections::HashMap<_, _> =
            rows.iter().map(|row| (row.id, row)).collect();
        let available = !existing.contains_key(&quest_id)
            && prerequisites
                .iter()
                .all(|id| existing.get(id).is_some_and(|row| row.completed));
        if !available {
            return Ok(false);
        }
        db.accept_quest(
            owner,
            QuestStart {
                id: quest_id,
                step: task_id,
                target_count,
            },
        )
        .map_err(io::Error::other)
    })
    .await
}

async fn complete_quest(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
    quest_id: i32,
    contact: Option<QuestNpc>,
) -> io::Result<Vec<Vec<u8>>> {
    let owner = visit.character().Id;
    let class = visit.character().Class;
    let Some(quest) = catalog.quest(quest_id) else {
        return Ok(Vec::new());
    };
    let rows = snapshot(db.clone(), owner).await?.rows;
    let Some(expected) = rows.iter().find(|row| row.id == quest_id && !row.completed) else {
        return Ok(Vec::new());
    };
    let expected_step = expected.step;
    let expected_terminal = expected.terminal_task;
    let ending = expected_terminal.unwrap_or(expected_step);
    if quest.turn_in_npc_at(ending) != contact {
        return Ok(Vec::new());
    }
    let reward = final_reward(quest, ending, visit.character().Level);
    let follow_catalog = catalog.clone();
    let delivery = contact
        .and_then(|_| quest.terminal_delivery(ending))
        .map(|task| (task.id, task_item_changes(task)));
    let item_changes = reward_item_changes(&reward, class);
    let gained_exp = reward.exp.max(0);
    let money_reward = reward.money.max(0);
    let previous_level = visit.character().Level;
    // A repeatable quest pays its reward and restarts at its first task.
    let repeat = quest
        .repeat_limit()
        .zip(quest.first_task().and_then(|task| {
            Some(QuestStart {
                id: quest_id,
                step: task.id,
                target_count: task.target_count()?,
            })
        }));
    let (completed, retry_delivery, progression) = with_database(db.clone(), move |db| {
        let current = db
            .progression(owner)
            .map_err(io::Error::other)?
            .ok_or_else(|| {
                io::Error::new(io::ErrorKind::NotFound, "character progression missing")
            })?;
        let rows = db.quest_journal(owner).map_err(io::Error::other)?;
        let Some(row) = rows.iter().find(|row| row.id == quest_id && !row.completed) else {
            return Ok((false, false, current));
        };
        if row.step != expected_step || row.terminal_task != expected_terminal {
            return Ok((false, false, current));
        }
        let delivering = row.step != 0;
        let mut items = if delivering {
            let Some((_, required)) = delivery.filter(|(step, _)| *step == row.step) else {
                return Ok((false, false, current));
            };
            required
        } else {
            Vec::new()
        };
        items.extend(item_changes);
        let follow_ups: Vec<_> = follow_catalog
            .chained_quests(quest_id)
            .filter(|quest| {
                quest.prerequisites().all(|id| {
                    id == quest_id || rows.iter().any(|saved| saved.id == id && saved.completed)
                })
            })
            .filter_map(|quest| {
                let task = quest.first_task()?;
                Some(QuestStart {
                    id: quest.quest_id,
                    step: task.id,
                    target_count: task.target_count()?,
                })
            })
            .collect();
        let progression = calculate_progression(current, gained_exp, money_reward, class);
        if let Some((limit, restart)) = repeat {
            let effects = QuestEffects {
                items,
                progression: Some(progression),
                ..Default::default()
            };
            let completed = db
                .repeat_quest_at_step(owner, quest_id, row.step, &effects, restart, limit)
                .map_err(io::Error::other)?;
            return Ok((completed, delivering, progression));
        }
        let completed = db
            .complete_quest_at_step(
                owner,
                quest_id,
                row.step,
                &QuestEffects {
                    items,
                    progression: Some(progression),
                    ..Default::default()
                },
                &follow_ups,
            )
            .map_err(io::Error::other)?;
        Ok((completed, delivering, progression))
    })
    .await?;
    if !completed {
        if retry_delivery {
            return system_chat("Bring the required items and leave room for the quest reward.");
        }
        return Ok(Vec::new());
    }
    let mut frames = visit.apply_progression(progression, gained_exp)?;
    frames.extend(inventory::initial(db.clone(), catalog.clone(), visit).await?);
    if visit.character().Level > previous_level {
        frames.extend(journal::initial(db.clone(), catalog.clone(), visit).await?);
    } else {
        frames.extend(journal::refresh(db.clone(), catalog.clone(), visit).await?);
    }
    frames.extend(refresh_markers(db, catalog, visit).await?);
    frames.extend(system_chat(&format!(
        "Completed Quest #{quest_id}! Earned {} XP, {} copper{}.",
        gained_exp,
        money_reward,
        if item_changes_len(&reward, class) > 0 {
            " and item(s)"
        } else {
            ""
        }
    ))?);
    Ok(frames)
}

/// GM completion: completes `quest_id` whatever its state and pays its final reward. Returns
/// the frames and the experience and copper paid, or `None` when the quest is unknown or the
/// reward does not fit in the inventory. The caller refreshes the journal.
pub(crate) async fn force_complete_quest(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
    quest_id: i32,
) -> io::Result<Option<(Vec<Vec<u8>>, i64, i64)>> {
    let Some(quest) = catalog.quest(quest_id) else {
        return Ok(None);
    };
    let owner = visit.character().Id;
    let class = visit.character().Class;
    let ending = quest.task(0).map_or(0, |task| task.id);
    let reward = final_reward(quest, ending, visit.character().Level);
    let items = reward_item_changes(&reward, class);
    let gained_exp = reward.exp.max(0);
    let money = reward.money.max(0);
    let progression = with_database(db.clone(), move |db| {
        let current = db
            .progression(owner)
            .map_err(io::Error::other)?
            .ok_or_else(|| {
                io::Error::new(io::ErrorKind::NotFound, "character progression missing")
            })?;
        let progression = calculate_progression(current, gained_exp, money, class);
        let effects = QuestEffects {
            items,
            progression: Some(progression),
            ..Default::default()
        };
        let completed = db
            .gm_complete_quest(owner, quest_id, &effects)
            .map_err(io::Error::other)?;
        Ok(completed.then_some(progression))
    })
    .await?;
    let Some(progression) = progression else {
        return Ok(None);
    };
    let mut frames = visit.apply_progression(progression, gained_exp)?;
    frames.extend(inventory::initial(db, catalog, visit).await?);
    Ok(Some((frames, gained_exp, money)))
}

fn final_reward(quest: &JournalQuest, ending: i32, level: i32) -> QuestReward {
    quest.final_reward_at(ending).map_or_else(
        || {
            if quest.rewards.is_empty() {
                QuestReward {
                    exp: 350 + i64::from(level) * 150,
                    money: 500 + i64::from(level) * 100,
                    items: Vec::new(),
                }
            } else {
                QuestReward {
                    exp: 0,
                    money: 0,
                    items: Vec::new(),
                }
            }
        },
        |reward| QuestReward {
            exp: reward.exp,
            money: reward.money,
            items: reward
                .items
                .iter()
                .map(|item| tera_datacenter::QuestRewardItem {
                    item_id: item.item_id,
                    amount: item.amount,
                    character_class: item.character_class,
                })
                .collect(),
        },
    )
}

fn item_changes_len(reward: &QuestReward, class: i32) -> usize {
    reward
        .items
        .iter()
        .filter(|item| {
            item.character_class
                .is_none_or(|required| required == class)
        })
        .count()
}

fn reward_item_changes(reward: &QuestReward, class: i32) -> Vec<QuestItemChange> {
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
        })
        .collect()
}

async fn credit_contact_objectives(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
    contact: QuestNpc,
    selection: Option<(i32, i32, i32)>,
) -> io::Result<Vec<Vec<u8>>> {
    let owner = visit.character().Id;
    let class = visit.character().Class;
    let rules = catalog.clone();
    let result = with_database(db.clone(), move |db| {
        let rows = db.quest_journal(owner).map_err(io::Error::other)?;
        let mut changed = false;
        let mut inventory = false;
        let mut gained_exp = 0i64;
        let mut progression = None;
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
            let (credits, next_id) = if task.kind() == BRANCH && task.branch_npc() == Some(contact)
            {
                let next = match selection {
                    Some((id, step, next))
                        if !task.branch_auto
                            && (id, step) == (row.id, row.step)
                            && task.branches.iter().any(|option| option.next_id == next) =>
                    {
                        Some(next)
                    }
                    None if task.branch_auto => {
                        let roll = getrandom::u32()
                            .map_err(|error| io::Error::other(error.to_string()))?;
                        task.automatic_branch(roll)
                    }
                    _ => None,
                };
                let Some(next) = next.filter(|&id| id > task.id && quest.task(id).is_some()) else {
                    continue;
                };
                (task.contact_credits(contact), Some(next))
            } else if selection.is_none() {
                let credits = match task.kind() {
                    1 | 4 | 7 => task.contact_credits(contact),
                    HUNT_DELIVER | GATHER_DELIVER => task.delivery_credits(contact, row.progress),
                    _ => continue,
                };
                (credits, task.next_id)
            } else {
                continue;
            };
            if credits.is_empty() {
                continue;
            }
            let next_task = next_id.and_then(|id| (id > task.id).then(|| quest.task(id)).flatten());
            let is_delivery = task.kind() == 7;
            if is_delivery && (next_task.is_none() || task.consumed_items.is_empty()) {
                // A final delivery consumes its items together with the turn-in reward.
                continue;
            }
            let step_reward = next_task.and_then(|_| quest.reward(task.reward_group));
            let mut items = task_item_changes(task);
            if let Some(reward) = step_reward {
                items.extend(reward_item_changes(reward, class));
            }
            let (next_step, next_count) = next_task
                .map(|task| (task.id, task.target_count().unwrap_or(0)))
                .unwrap_or((0, 0));
            let progression_effect = if let Some(reward) = step_reward
                && (reward.exp > 0 || reward.money > 0)
            {
                let current = db
                    .progression(owner)
                    .map_err(io::Error::other)?
                    .ok_or_else(|| {
                        io::Error::new(io::ErrorKind::NotFound, "character progression missing")
                    })?;
                Some(calculate_progression(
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
            let saved = if is_delivery {
                db.advance_quest(owner, row.id, task.id, &transition)
            } else {
                db.record_objectives(owner, row.id, task.id, &credits, &transition)
            };
            if let Some(saved) = saved.map_err(io::Error::other)? {
                changed = true;
                let advanced = saved.step != task.id;
                inventory |= advanced && !transition.effects.items.is_empty();
                if advanced && let Some(reward) = step_reward {
                    gained_exp = gained_exp.saturating_add(reward.exp.max(0));
                    if reward.exp > 0 || reward.money > 0 {
                        progression = db.progression(owner).map_err(io::Error::other)?;
                    }
                }
            }
        }
        Ok(ContactProgress {
            changed,
            inventory,
            gained_exp,
            progression,
        })
    })
    .await?;
    let mut frames = Vec::new();
    if let Some(progression) = result.progression {
        frames.extend(visit.apply_progression(progression, result.gained_exp)?);
    }
    if result.inventory {
        frames.extend(inventory::initial(db.clone(), catalog.clone(), visit).await?);
    }
    if result.changed {
        frames.extend(journal::refresh(db.clone(), catalog.clone(), visit).await?);
        let territory_changes = territory::apply(db.clone(), catalog.clone(), visit, None).await?;
        if territory_changes.journal {
            frames.extend(journal::refresh(db.clone(), catalog.clone(), visit).await?);
        }
        if territory_changes.inventory {
            frames.extend(inventory::initial(db, catalog, visit).await?);
        }
    }
    Ok(frames)
}

#[cfg(test)]
mod prerequisite_tests {
    use super::*;

    #[test]
    fn quest_offer_requires_every_completed_prerequisite() {
        let quest: JournalQuest = serde_json::from_str(
            r#"{"QuestId":340,"IsMission":false,"RequiredQuestId":337,"RequiredQuestIds":[338],
                "Tasks":[{"Id":1,"Kind":1,"Objectives":[{"Targets":[{"HuntingZoneId":9,"TemplateId":1}],"RequiredCount":1}]}]}"#,
        ).unwrap();
        let mut first = tera_database::SavedQuest {
            id: 337,
            step: 0,
            progress: 1,
            target_count: 1,
            completed: true,
            terminal_task: None,
        };
        let second = tera_database::SavedQuest { id: 338, ..first };
        assert!(!can_offer(&quest, &[(337, &first)].into()));
        assert!(can_offer(&quest, &[(337, &first), (338, &second)].into()));
        first.completed = false;
        assert!(!can_offer(&quest, &[(337, &first), (338, &second)].into()));
    }
}
