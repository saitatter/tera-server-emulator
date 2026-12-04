// SPDX-License-Identifier: AGPL-3.0-only
use std::{
    collections::{BTreeMap, BTreeSet, HashMap, HashSet},
    sync::{Arc, Mutex},
};
use tera_protocol::packets::{S_SPAWN_NPC, S_SPAWN_USER};
use tokio::sync::mpsc;

#[derive(Clone)]
pub struct Player {
    pub id: i32,
    pub name: String,
    pub zone: i32,
    pub level: i32,
    pub x: f32,
    pub y: f32,
    pub z: f32,
    pub class: i32,
    pub race: i32,
    pub gender: i32,
    pub hp: i64,
    pub mp: i32,
    pub max_hp: i64,
    pub max_mp: i32,
    pub mana: crate::vitals::ManaState,
    pub incoming_stats: crate::stats::IncomingStats,
    pub abnormalities: HashMap<u32, tokio::time::Instant>,
    pub mailbox: mpsc::Sender<Vec<u8>>,
    pub work_mailbox: mpsc::Sender<WorkEvent>,
    pub avatar: Arc<S_SPAWN_USER>,
    pub heading: i16,
    pub displayed: BTreeSet<i32>,
    pub companion: Option<S_SPAWN_NPC>,
    pub displayed_companions: BTreeMap<i32, u64>,
    pub visible_npcs: HashSet<u64>,
    /// Quest another player in the same space offered to share.
    pub pending_quest_share: Option<i32>,
}

pub enum WorkEvent {
    RefreshNpcs,
    Abnormality {
        origin: [f32; 3],
        radius: f32,
        id: u32,
        duration_ms: u64,
    },
}

impl Player {
    pub fn game_id(&self) -> u64 {
        game_id(self.id)
    }
}

pub fn game_id(id: i32) -> u64 {
    0x0000_8000_0000_0000 | u64::from(id as u32)
}

#[derive(Default)]
pub struct Online {
    pub players: BTreeMap<i32, Player>,
    pub solo_zones: BTreeSet<i32>,
}

impl Online {
    pub fn same_space(&self, first: &Player, second: &Player) -> bool {
        first.zone == second.zone && !self.solo_zones.contains(&first.zone)
    }
}

pub type Players = Arc<Mutex<Online>>;

pub fn find_player(players: &Players, name: &str) -> Option<Player> {
    players
        .lock()
        .unwrap()
        .players
        .values()
        .find(|player| player.name.eq_ignore_ascii_case(name))
        .cloned()
}
