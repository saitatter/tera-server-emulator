// SPDX-License-Identifier: AGPL-3.0-only

use std::{collections::HashMap, io, sync::Arc};

use tera_database::{QuestEffects, QuestItemChange, QuestStart, QuestTransition};
use tera_datacenter::RuntimeCatalog;

use crate::{
    lobby::{Database, with_database},
    world::Visit,
};

#[derive(Default)]
pub struct Changes {
    pub journal: bool,
    pub inventory: bool,
}

pub async fn apply(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &Visit,
    before: Option<(i32, [f32; 3])>,
) -> io::Result<Changes> {
    let location = visit.location();
    if visit.vitals().hp <= 0 {
        return Ok(Changes::default());
    }
    let candidates: Vec<_> = catalog
        .territory_quests(location.0)
        .filter(|quest| quest.crosses_area(before, location))
        .map(|quest| quest.quest_id)
        .collect();
    if candidates.is_empty() {
        return Ok(Changes::default());
    }
    let owner = visit.character().Id;
    with_database(db, move |db| {
        let rows: HashMap<_, _> = db
            .quest_journal(owner)
            .map_err(io::Error::other)?
            .into_iter()
            .map(|row| (row.id, row))
            .collect();
        let mut changes = Changes::default();
        for id in candidates {
            let quest = catalog.quest(id).unwrap();
            let step = if let Some(row) = rows.get(&id) {
                if row.completed || row.step <= 0 {
                    continue;
                }
                row.step
            } else {
                if quest.requires_explicit_start
                    || !quest.has_supported_task()
                    || quest.required_quest_id != 0
                        && !rows
                            .get(&quest.required_quest_id)
                            .is_some_and(|row| row.completed)
                    || !quest
                        .start_area
                        .as_ref()
                        .is_some_and(|area| area.entered(before, location))
                {
                    continue;
                }
                let Some((step, target_count)) = quest
                    .first_task()
                    .and_then(|task| Some((task.id, task.target_count()?)))
                else {
                    continue;
                };
                if !db
                    .accept_quest(
                        owner,
                        QuestStart {
                            id,
                            step,
                            target_count,
                        },
                    )
                    .map_err(io::Error::other)?
                {
                    continue;
                }
                changes.journal = true;
                step
            };
            let Some(task) = quest.task(step) else {
                continue;
            };
            let Some(area) = task
                .reach_area()
                .filter(|area| area.entered(before, location))
            else {
                continue;
            };
            let credits = task.territory_credits(area.territory_id);
            if credits.is_empty() || task.reward_group != 0 {
                continue;
            }
            let (next_step, next_target_count) = if let Some(id) = task.next_id {
                let Some(goal) = quest
                    .task(id)
                    .and_then(|next| next.target_count())
                    .filter(|_| id > task.id)
                else {
                    continue;
                };
                (id, goal)
            } else {
                (0, 0)
            };
            let mut items = Vec::new();
            for (group, sign, restore_missing) in [
                (&task.consumed_items, -1, false),
                (&task.granted_items, 1, false),
                (&task.restored_items, 1, true),
            ] {
                items.extend(
                    group
                        .iter()
                        .filter(|item| item.item_id != 0 && item.amount > 0)
                        .map(|amount| QuestItemChange {
                            item: amount.item_id,
                            amount: amount.amount * sign,
                            restore_missing,
                        }),
                );
            }
            let transition = QuestTransition {
                next_step,
                next_target_count,
                complete: next_step == 0 && quest.auto_complete,
                effects: QuestEffects {
                    items,
                    ..Default::default()
                },
            };
            if let Some(updated) = db
                .record_objectives(owner, id, task.id, &credits, &transition)
                .map_err(io::Error::other)?
            {
                changes.journal = true;
                changes.inventory |= updated.step != step && !transition.effects.items.is_empty();
            }
        }
        Ok(changes)
    })
    .await
}
