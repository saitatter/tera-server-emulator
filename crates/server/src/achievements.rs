// SPDX-License-Identifier: AGPL-3.0-only
//! Achievement progress: event counters, condition checks, accomplishment and rewards.
//!
//! GF `AchievementList` conditions are either a state `check` or an event `count` of a
//! condition template. Event counters are kept per character and template, so every
//! achievement counting monster kills shares one counter, as the historical server does.

use std::{
    collections::{HashMap, HashSet},
    io,
    sync::Arc,
};

use tera_datacenter::{AchievementCondition, RuntimeCatalog};
use tera_protocol::{packets::*, wire::Packet};

use crate::{
    inventory,
    npcs::GOLD_ITEM_ID,
    persistence::{Database, with_database},
    social::system_chat,
    world::Visit,
};

/// Count templates.
const DEATHS: i32 = 1001;
const QUESTS_COMPLETED: i32 = 1002;
const MONEY_EARNED: i32 = 1003;
const PARTIES_MADE: i32 = 1005;
const PARTIES_JOINED: i32 = 1006;
const MONSTER_KILLS: i32 = 1009;
const BOSS_KILLS: i32 = 1010;
const ITEMS_LOOTED: i32 = 1018;
const ENCHANTS: i32 = 1025;
/// Counted per abnormality (`value1`), the target is `max`.
const ABNORMALITY_RECEIVED: i32 = 1074;
/// Counted per item (`value1`), the target is `max`.
const ITEM_USED: i32 = 1075;
/// Check templates.
const JOINED_PARTY: i32 = 1077;
const LEVEL: i32 = 4002;
const MONEY_HELD: i32 = 4003;
const QUEST: i32 = 4012;
const FRIENDS: i32 = 4020;
const ENCHANT_LEVEL: i32 = 4021;
const ACHIEVEMENT: i32 = 4023;
const ITEM_BOUGHT: i32 = 4030;
const ABNORMALITY_SUFFERED: i32 = 4032;
const QUEST_COMPLETED: i32 = 4037;

/// Something the character did that achievements count.
#[derive(Clone, Copy)]
pub enum Event {
    Death,
    Kill {
        boss: bool,
    },
    QuestCompleted,
    Looted,
    MoneyEarned(i64),
    PartyMade,
    PartyJoined,
    /// A successful enchant to this level.
    Enchanted(i64),
    Abnormality(u32),
    ItemUsed(u32),
    ItemBought(u32),
    /// Nothing to count: re-check state conditions (friends, level, money).
    Check,
}

/// How an event changes a counter.
enum Change {
    Add(i32, i64, i64),
    Raise(i32, i64, i64),
}

impl Event {
    fn changes(self) -> Vec<Change> {
        use Change::{Add, Raise};
        match self {
            Self::Death => vec![Add(DEATHS, 0, 1)],
            Self::Kill { boss: false } => vec![Add(MONSTER_KILLS, 0, 1)],
            Self::Kill { boss: true } => vec![Add(MONSTER_KILLS, 0, 1), Add(BOSS_KILLS, 0, 1)],
            Self::QuestCompleted => vec![Add(QUESTS_COMPLETED, 0, 1)],
            Self::Looted => vec![Add(ITEMS_LOOTED, 0, 1)],
            Self::MoneyEarned(amount) if amount > 0 => vec![Add(MONEY_EARNED, 0, amount)],
            Self::PartyMade => vec![Add(PARTIES_MADE, 0, 1)],
            Self::PartyJoined => vec![Add(PARTIES_JOINED, 0, 1)],
            Self::Enchanted(level) => vec![Add(ENCHANTS, 0, 1), Raise(ENCHANT_LEVEL, 0, level)],
            Self::Abnormality(id) => vec![Add(ABNORMALITY_RECEIVED, i64::from(id), 1)],
            Self::ItemUsed(item) => vec![Add(ITEM_USED, i64::from(item), 1)],
            Self::ItemBought(item) => vec![Add(ITEM_BOUGHT, i64::from(item), 1)],
            Self::MoneyEarned(_) | Self::Check => Vec::new(),
        }
    }
}

/// What the conditions are checked against.
struct State {
    events: HashMap<(i32, i64), i64>,
    level: i32,
    money: i64,
    friends: usize,
    quests: HashSet<i32>,
    accomplished: HashSet<i32>,
}

impl State {
    fn event(&self, template: i32, param: i64) -> i64 {
        self.events.get(&(template, param)).copied().unwrap_or(0)
    }

    fn satisfies(&self, condition: &AchievementCondition) -> bool {
        let target = condition.value.max(1);
        let param = condition.param;
        if condition.count {
            return match condition.template {
                DEATHS | QUESTS_COMPLETED | MONEY_EARNED | PARTIES_MADE | PARTIES_JOINED
                | MONSTER_KILLS | BOSS_KILLS | ITEMS_LOOTED | ENCHANTS => {
                    self.event(condition.template, 0) >= target
                }
                ABNORMALITY_RECEIVED | ITEM_USED => self.event(condition.template, param) >= target,
                _ => false,
            };
        }
        match condition.template {
            LEVEL => i64::from(self.level) >= param.max(1),
            MONEY_HELD => self.money >= target,
            QUEST | QUEST_COMPLETED => {
                i32::try_from(param).is_ok_and(|id| self.quests.contains(&id))
            }
            ACHIEVEMENT => i32::try_from(param).is_ok_and(|id| self.accomplished.contains(&id)),
            FRIENDS => self.friends as i64 >= param.max(1),
            ENCHANT_LEVEL => self.event(ENCHANT_LEVEL, 0) >= param.max(1),
            ITEM_BOUGHT => self.event(ITEM_BOUGHT, param) >= 1,
            ABNORMALITY_SUFFERED => self.event(ABNORMALITY_RECEIVED, param) >= 1,
            JOINED_PARTY => self.event(PARTIES_JOINED, 0) + self.event(PARTIES_MADE, 0) >= target,
            _ => false,
        }
    }
}

/// Counts the events, then accomplishes every active achievement whose conditions all hold
/// and pays its rewards. Returns the client updates: a fresh achievement list, a notice per
/// achievement and the inventory when a reward arrived. With no events it only checks states
/// (level, money, quests), which catches up on older progress at world entry.
pub async fn record(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
    events: &[Event],
) -> io::Result<Vec<Vec<u8>>> {
    let owner = visit.character().Id;
    let class = visit.character().Class;
    let changes: Vec<Change> = events.iter().flat_map(|event| event.changes()).collect();
    let rules = catalog.clone();
    let (accomplished, rewarded) = with_database(db.clone(), move |store| {
        for change in changes {
            match change {
                Change::Add(template, param, amount) => {
                    store
                        .add_achievement_event(owner, template, param, amount)
                        .map_err(io::Error::other)?;
                }
                Change::Raise(template, param, value) => store
                    .raise_achievement_event(owner, template, param, value)
                    .map_err(io::Error::other)?,
            }
        }
        let progression = store
            .progression(owner)
            .map_err(io::Error::other)?
            .ok_or_else(|| io::Error::new(io::ErrorKind::NotFound, "progression missing"))?;
        let mut state = State {
            events: store.achievement_events(owner).map_err(io::Error::other)?,
            friends: store.friend_count(owner).map_err(io::Error::other)?,
            level: progression.level,
            money: progression.money,
            quests: store
                .quest_completion_times(owner)
                .map_err(io::Error::other)?
                .into_iter()
                .map(|(quest, _)| quest)
                .collect(),
            accomplished: store
                .accomplished_achievements(owner)
                .map_err(io::Error::other)?
                .into_iter()
                .map(|(id, _)| id)
                .collect(),
        };
        let now = unix_seconds();
        let mut accomplished = Vec::new();
        let mut rewarded = false;
        // Achievements can require other achievements, so repeat until nothing changes.
        loop {
            let before = accomplished.len();
            for achievement in rules.achievements(class) {
                if !achievement.active
                    || achievement.conditions.is_empty()
                    || state.accomplished.contains(&achievement.id)
                    || !achievement
                        .conditions
                        .iter()
                        .all(|condition| state.satisfies(condition))
                {
                    continue;
                }
                if !store
                    .accomplish_achievement(owner, achievement.id, now)
                    .map_err(io::Error::other)?
                {
                    continue;
                }
                state.accomplished.insert(achievement.id);
                accomplished.push(achievement.id);
                for item in achievement
                    .reward_items
                    .iter()
                    .filter(|item| item.character_class.is_none_or(|only| only == class))
                {
                    rewarded |= store
                        .grant_loot(owner, item.item_id, item.amount, GOLD_ITEM_ID)
                        .map_err(io::Error::other)?
                        .is_some();
                }
                if let Ok(money) = u32::try_from(achievement.money)
                    && money > 0
                {
                    rewarded |= store
                        .grant_loot(owner, GOLD_ITEM_ID, money, GOLD_ITEM_ID)
                        .map_err(io::Error::other)?
                        .is_some();
                }
            }
            if accomplished.len() == before {
                break;
            }
        }
        Ok((accomplished, rewarded))
    })
    .await?;
    if accomplished.is_empty() {
        return Ok(Vec::new());
    }
    let mut frames = vec![list(db.clone(), &catalog, visit).await?];
    for id in &accomplished {
        frames.extend(system_chat(&format!("Achievement accomplished (#{id}).",))?);
    }
    if rewarded {
        frames.extend(inventory::initial(db, catalog, visit).await?);
    }
    Ok(frames)
}

/// `S_LOAD_ACHIEVEMENT_LIST`: the accomplished achievements, how many the class can earn and
/// the laurel points of the accomplished ones.
pub async fn list(db: Database, catalog: &RuntimeCatalog, visit: &Visit) -> io::Result<Vec<u8>> {
    let owner = visit.character().Id;
    let done: HashMap<i32, i64> = with_database(db, move |store| {
        store
            .accomplished_achievements(owner)
            .map_err(io::Error::other)
    })
    .await?
    .into_iter()
    .collect();
    let eligible: Vec<_> = catalog
        .achievements(visit.character().Class)
        .filter(|achievement| achievement.active)
        .collect();
    let completed: Vec<_> = eligible
        .iter()
        .filter_map(|achievement| {
            let time = *done.get(&achievement.id)?;
            Some((achievement.points, achievement.id, time))
        })
        .collect();
    S_LOAD_ACHIEVEMENT_LIST {
        GameId: visit.game_id(),
        Possible: eligible.len() as u32,
        Accomplished: completed.len() as u32,
        LaurelPoints: completed
            .iter()
            .map(|&(points, ..)| points.max(0) as u32)
            .sum(),
        Achievements: completed
            .into_iter()
            .map(|(_, id, time)| AchievementCompletion {
                Id: id as u32,
                CompletionTime: time.max(0) as u64,
            })
            .collect(),
        ..Default::default()
    }
    .encode()
}

fn unix_seconds() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_or(0, |elapsed| elapsed.as_secs() as i64)
}
