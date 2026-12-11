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

mod quest_flow;
mod world_npcs;

pub(crate) use quest_flow::*;
pub(crate) use world_npcs::*;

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
    Branch {
        quest: i32,
        step: i32,
        next: i32,
    },
    /// A quest conversation at this NPC: the quest, its task and the task's dialogue.
    Story {
        quest: i32,
        task: i32,
        text: u32,
    },
    /// The confirmation button of a quest conversation: only pressing it counts the talk
    /// objective of `task`, and turns the quest in when that was its last step.
    Confirm {
        quest: i32,
        task: i32,
    },
}

impl Choice {
    /// The quest a menu entry stands for. The historical server gives such a button the quest
    /// ID as its button ID; the GF client drops quest-icon buttons without it.
    fn quest(&self) -> Option<i32> {
        match *self {
            Self::ViewOffer(quest)
            | Self::Accept(quest)
            | Self::TurnIn(quest)
            | Self::Story { quest, .. } => Some(quest),
            _ => None,
        }
    }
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
        let registry = npcs.lock();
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
        // Quest conversations wait in the NPC's menu, as in the official flow: the player
        // picks the quest, and only then does its talk objective count.
        let before = snapshot(db.clone(), visit.character().Id).await?;
        let stories: Vec<Choice> = before
            .rows
            .iter()
            .filter(|row| !row.completed)
            .filter_map(|row| {
                let quest = catalog.quest(row.id)?;
                let task = quest.story_dialog(row.terminal_task.unwrap_or(row.step), contact)?;
                Some(Choice::Story {
                    quest: quest.quest_id,
                    task: task.id,
                    text: task.dialog_text_id(),
                })
            })
            .take(5)
            .collect();
        let deferred: Vec<i32> = stories
            .iter()
            .filter_map(|choice| match choice {
                Choice::Story { quest, .. } => Some(*quest),
                _ => None,
            })
            .collect();
        let mut frames = credit_contact_objectives(
            db.clone(),
            catalog.clone(),
            visit,
            contact,
            ContactCredit::Contact {
                deferred: deferred.clone(),
            },
        )
        .await?;
        let snapshot = snapshot(db.clone(), visit.character().Id).await?;
        frames.extend(visit.dialogs.reconcile_markers(&catalog, &snapshot.rows)?);
        let (offers, offer_buttons) = build_choices(&catalog, contact, &snapshot.rows);
        let mut choices = Vec::new();
        let mut buttons = Vec::new();
        for story in stories {
            let Choice::Story { quest, .. } = story else {
                continue;
            };
            let title = catalog.quest(quest).map_or_else(
                || format!("Quest {quest}"),
                |journal| safe_title(&journal.title, quest),
            );
            let state = catalog
                .quest(quest)
                .zip(match story {
                    Choice::Story { task, .. } => Some(task),
                    _ => None,
                })
                .and_then(|(journal, task)| journal.task(task))
                .map_or(QuestButton::Active, |task| {
                    if task.reward_group != 0 {
                        QuestButton::TurnIn
                    } else {
                        QuestButton::Active
                    }
                });
            let kind = catalog
                .quest(quest)
                .map_or(OPTION_BUTTON, |journal| quest_button(journal, state));
            choices.push(story);
            buttons.push(button(&title, choices.len() as u32, kind));
        }
        // A quest with a conversation here is turned in, or branches, inside that conversation.
        for (choice, mut entry) in offers.into_iter().zip(offer_buttons) {
            let in_story = match choice {
                Choice::TurnIn(id) | Choice::Branch { quest: id, .. } => deferred.contains(&id),
                _ => false,
            };
            if choices.len() >= 5 || in_story {
                continue;
            }
            choices.push(choice);
            entry.Id = choices.len() as u32;
            entry.Index = entry.Id;
            buttons.push(entry);
        }
        push_source_entries(&catalog, source, &mut choices, &mut buttons);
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
        for (choice, entry) in choices.iter().zip(buttons.iter_mut()) {
            if let Some(quest) = choice.quest() {
                entry.Id = quest as u32;
            }
        }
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
                Type: MENU_DIALOG,
                Key1: contact.template_id,
                Key2: u32::from(contact.hunting_zone_id),
                TextId: source_dialog_text_id(&catalog, source),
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
        // The client may answer a quest entry with its button ID (the quest ID) instead of its
        // position.
        let mut request = request;
        if request.Index as usize > current.choices.len() + 1
            && let Some(position) = current
                .choices
                .iter()
                .position(|choice| choice.quest() == i32::try_from(request.Index).ok())
        {
            request.Index = position as u32 + 1;
        }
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
                    if let Some(packet) = open_offer(&catalog, visit, dialog, quest_id)? {
                        return Ok(vec![packet]);
                    }
                }
                Choice::Accept(quest_id) => {
                    if let Some(started) = start_quest(
                        db.clone(),
                        catalog.clone(),
                        visit,
                        quest_id,
                        QuestOrigin::Npc(dialog.npc),
                    )
                    .await?
                    {
                        frames.extend(started);
                    }
                }
                Choice::TurnIn(quest_id) => {
                    if turn_in(db, catalog, visit, &dialog, quest_id, &mut frames).await? {
                        return Ok(frames);
                    }
                }
                Choice::Confirm { quest, task } => {
                    frames.extend(
                        credit_contact_objectives(
                            db.clone(),
                            catalog.clone(),
                            visit,
                            dialog.npc,
                            ContactCredit::Story { quest, task },
                        )
                        .await?,
                    );
                    let snapshot = snapshot(db.clone(), visit.character().Id).await?;
                    frames.extend(visit.dialogs.reconcile_markers(&catalog, &snapshot.rows)?);
                    let row = snapshot
                        .rows
                        .iter()
                        .find(|row| row.id == quest && !row.completed);
                    let journal = catalog.quest(quest);
                    if journal
                        .zip(row)
                        .is_some_and(|(journal, row)| ends_here(journal, row, dialog.npc))
                    {
                        if turn_in(db, catalog, visit, &dialog, quest, &mut frames).await? {
                            return Ok(frames);
                        }
                    } else if let Some(next) = journal.zip(row).and_then(|(journal, row)| {
                        journal
                            .story_dialog(row.step, dialog.npc)
                            .filter(|next| row.step > 0 && next.id != task)
                    }) {
                        // The next step continues the conversation with the same NPC.
                        let (next, text) = (next.id, next.dialog_text_id());
                        frames.extend(
                            open_story(db, catalog, visit, dialog, quest, next, text).await?,
                        );
                        return Ok(frames);
                    }
                }
                Choice::Branch { quest, step, next } => {
                    frames.extend(
                        credit_contact_objectives(
                            db.clone(),
                            catalog.clone(),
                            visit,
                            dialog.npc,
                            ContactCredit::Branch { quest, step, next },
                        )
                        .await?,
                    );
                    frames.extend(refresh_markers(db, catalog, visit).await?);
                }
                Choice::Story { quest, task, text } => {
                    frames.extend(open_story(db, catalog, visit, dialog, quest, task, text).await?);
                    return Ok(frames);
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

/// Shows a quest's offer text and rewards with the single Accept bar (button type 5, the
/// interaction key), as GF does; closing the window declines.
fn open_offer(
    catalog: &RuntimeCatalog,
    visit: &mut Visit,
    dialog: Dialog,
    quest_id: i32,
) -> io::Result<Option<Vec<u8>>> {
    let Some(quest) = catalog.quest(quest_id) else {
        return Ok(None);
    };
    visit.dialogs.next_id = visit.dialogs.next_id.wrapping_add(1).max(1);
    let id = visit.dialogs.next_id;
    let packet = S_DIALOG {
        Buttons: vec![button("Accept", 1, COMPLETE_BUTTON)],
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
    }
    .encode()?;
    visit.dialogs.active = Some(Dialog {
        id,
        choices: vec![Choice::Accept(quest_id)],
        ..dialog
    });
    Ok(Some(packet))
}

/// Whether the quest is ready to be turned in to `npc` now.
fn ends_here(quest: &JournalQuest, row: &SavedQuest, npc: QuestNpc) -> bool {
    quest.turn_in_npc_at(row.terminal_task.unwrap_or(row.step)) == Some(npc)
        && (row.step == 0 || quest.terminal_delivery(row.step).is_some())
}

/// Whether confirming the talk objective of the current step finishes the quest at `npc`.
fn talk_ends_here(quest: &JournalQuest, row: &SavedQuest, npc: QuestNpc) -> bool {
    row.step > 0
        && quest.task(row.step).is_some_and(|task| {
            matches!(task.kind(), 1 | 4)
                && task.next_id.is_none()
                && task.branches.is_empty()
                && !task.contact_credits(npc).is_empty()
        })
        && quest.turn_in_npc_at(row.step) == Some(npc)
}

/// Turns the quest in and reopens the NPC menu when the NPC still has quests or services, so
/// the player chooses the next quest from the list instead of jumping straight into its offer
/// dialog. Returns whether the menu was reopened (the caller closes the dialog otherwise).
async fn turn_in(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
    dialog: &Dialog,
    quest_id: i32,
    frames: &mut Vec<Vec<u8>>,
) -> io::Result<bool> {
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
    let snapshot = snapshot(db, visit.character().Id).await?;
    let (mut choices, mut buttons) = build_choices(&catalog, dialog.npc, &snapshot.rows);
    push_source_entries(&catalog, dialog.source, &mut choices, &mut buttons);
    if buttons.is_empty() {
        return Ok(false);
    }
    visit.dialogs.next_id = visit.dialogs.next_id.wrapping_add(1).max(1);
    let id = visit.dialogs.next_id;
    for (choice, entry) in choices.iter().zip(buttons.iter_mut()) {
        if let Some(quest) = choice.quest() {
            entry.Id = quest as u32;
        }
    }
    let (npc, actor, source) = (dialog.npc, dialog.actor, dialog.source);
    visit.dialogs.active = Some(Dialog {
        actor,
        npc,
        source,
        choices,
        id,
    });
    frames.push(
        S_DIALOG {
            Buttons: buttons,
            GameId: actor,
            Type: MENU_DIALOG,
            Key1: npc.template_id,
            Key2: u32::from(npc.hunting_zone_id),
            TextId: source_dialog_text_id(&catalog, source),
            Id: id,
            ..Default::default()
        }
        .encode()?,
    );
    Ok(true)
}

/// Plays the quest conversation picked in the NPC's menu. Its talk objective counts only when
/// the player presses the confirmation button; closing the window leaves it pending. A quest
/// that ends here shows its rewards and turns in on that button.
async fn open_story(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
    dialog: Dialog,
    quest_id: i32,
    task_id: i32,
    text_id: u32,
) -> io::Result<Vec<Vec<u8>>> {
    let mut frames = Vec::new();
    let snapshot = snapshot(db, visit.character().Id).await?;
    let row = snapshot
        .rows
        .iter()
        .find(|row| row.id == quest_id && !row.completed);
    // The talk of the current step is still pending until the player confirms it.
    let pending = row.is_some_and(|row| row.step > 0 && row.step == task_id);
    let turn_in = catalog.quest(quest_id).zip(row).filter(|(quest, row)| {
        ends_here(quest, row, dialog.npc) || (pending && talk_ends_here(quest, row, dialog.npc))
    });
    let confirm = Choice::Confirm {
        quest: quest_id,
        task: task_id,
    };
    // The task's own completion label (`완료버튼Text`, such as "Right. Okay.") closes the
    // conversation, as in the historical dialogs.
    let label = catalog
        .quest(quest_id)
        .and_then(|quest| quest.task(task_id))
        .and_then(|task| task.complete_button.as_deref())
        .map(|text| safe_title(text, quest_id));
    let (choices, buttons, rewards) = match turn_in {
        Some((quest, row)) => (
            vec![if pending {
                confirm
            } else {
                Choice::TurnIn(quest_id)
            }],
            vec![button(
                &label
                    .clone()
                    .unwrap_or_else(|| format!("Complete {}", safe_title(&quest.title, quest_id))),
                1,
                COMPLETE_BUTTON,
            )],
            vec![dialog_reward(
                quest,
                row.terminal_task.unwrap_or(row.step),
                visit.character().Class,
                snapshot.progression.level,
            )],
        ),
        // A manual branch task offers its options inside the conversation.
        None => {
            let (offers, labels) = build_choices(&catalog, dialog.npc, &snapshot.rows);
            let mut choices = Vec::new();
            let mut buttons = Vec::new();
            for (choice, mut entry) in offers.into_iter().zip(labels) {
                if matches!(choice, Choice::Branch { quest, .. } if quest == quest_id) {
                    choices.push(choice);
                    entry.Id = choices.len() as u32;
                    entry.Index = entry.Id;
                    buttons.push(entry);
                }
            }
            if choices.is_empty() {
                let close = label.unwrap_or_else(|| "Continue".to_owned());
                buttons.push(button(&close, 1, COMPLETE_BUTTON));
                if pending {
                    choices.push(confirm);
                }
            }
            (choices, buttons, Vec::new())
        }
    };
    visit.dialogs.next_id = visit.dialogs.next_id.wrapping_add(1).max(1);
    let id = visit.dialogs.next_id;
    let packet = S_DIALOG {
        Buttons: buttons,
        QuestRewards: rewards,
        GameId: dialog.actor,
        Type: 3,
        Key1: quest_id as u32,
        QuestTaskId: task_id as u32,
        TextId: text_id,
        Id: id,
        ..Default::default()
    };
    visit.dialogs.active = Some(Dialog {
        id,
        choices,
        ..dialog
    });
    frames.push(packet.encode()?);
    Ok(frames)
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
            buttons.push(button(&label, choices.len() as u32, OPTION_BUTTON));
        }
    }
    for row in rows.iter().filter(|row| !row.completed) {
        if catalog.quest(row.id).is_some_and(|quest| {
            quest.turn_in_npc_at(row.terminal_task.unwrap_or(row.step)) == Some(contact)
                && (row.step == 0 || quest.terminal_delivery(row.step).is_some())
        }) && choices.len() < 5
        {
            choices.push(Choice::TurnIn(row.id));
            let (title, kind) = catalog.quest(row.id).map_or_else(
                || (format!("Quest {}", row.id), OPTION_BUTTON),
                |quest| {
                    (
                        safe_title(&quest.title, row.id),
                        quest_button(quest, QuestButton::TurnIn),
                    )
                },
            );
            buttons.push(button(
                &format!("Complete {title}"),
                choices.len() as u32,
                kind,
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
        buttons.push(button(
            &label,
            choices.len() as u32,
            quest_button(quest, QuestButton::Available),
        ));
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

/// Dialog type of the NPC menu. The GF client opens its menu window (the one that lists quest
/// entries) only for type 1; every other type opens the conversation window, which drops
/// quest-icon buttons and leaves only Cancel.
const MENU_DIALOG: u32 = 1;
/// Button type of a branch option or service entry.
const OPTION_BUTTON: u32 = 1;
/// Button type of the historical task completion button (`완료버튼Text`); the GF client draws
/// it as the bar at the bottom of the conversation with the interaction key.
const COMPLETE_BUTTON: u32 = 5;

#[derive(Clone, Copy)]
enum QuestButton {
    Available,
    Active,
    TurnIn,
}

/// Historical NPC menu button types of a quest entry: they choose the quest icon. Guild,
/// daily and the other quest types (and the repeatable variants, one higher) are not
/// modelled yet.
fn quest_button(quest: &JournalQuest, state: QuestButton) -> u32 {
    match (state, quest.is_mission) {
        (QuestButton::Available, false) => 27,
        (QuestButton::Available, true) => 14,
        (QuestButton::Active, false) => 37,
        (QuestButton::Active, true) => 16,
        (QuestButton::TurnIn, false) => 20,
        (QuestButton::TurnIn, true) => 13,
    }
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

/// Appends the source's shop and service entries after its quest entries, within the menu's
/// five-button limit.
fn push_source_entries(
    catalog: &RuntimeCatalog,
    source: ActorSource,
    choices: &mut Vec<Choice>,
    buttons: &mut Vec<DialogButtonEntry>,
) {
    if let ActorSource::Storefront(index) = source
        && choices.len() < 5
    {
        choices.push(Choice::Shop(index));
        buttons.push(button("Open Shop", choices.len() as u32, OPTION_BUTTON));
    }
    for service in source_services(catalog, source) {
        let (choice, label) = match service {
            QuestActorService::Banker => (Choice::Banker, "Open Bank"),
            QuestActorService::SkillTrainer => (Choice::SkillTrainer, "Tactics & Skills"),
        };
        if choices.len() >= 5 {
            break;
        }
        choices.push(choice);
        buttons.push(button(label, choices.len() as u32, OPTION_BUTTON));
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
