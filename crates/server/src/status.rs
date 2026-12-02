// SPDX-License-Identifier: AGPL-3.0-only
use axum::{Json, Router, extract::State, routing::get};
use serde::Serialize;
use std::{
    collections::{BTreeMap, BTreeSet},
    sync::{Arc, Mutex},
};
use tera_protocol::packets::{S_SPAWN_NPC, S_SPAWN_USER};
use tokio::sync::mpsc;

#[derive(Clone, Serialize)]
pub struct Player {
    #[serde(skip)]
    pub id: i32,
    pub name: String,
    pub zone: i32,
    pub level: i32,
    #[serde(serialize_with = "rounded")]
    pub x: f32,
    #[serde(serialize_with = "rounded")]
    pub y: f32,
    #[serde(serialize_with = "rounded")]
    pub z: f32,
    #[serde(skip)]
    pub class: i32,
    #[serde(skip)]
    pub race: i32,
    #[serde(skip)]
    pub gender: i32,
    #[serde(skip)]
    pub hp: i64,
    #[serde(skip)]
    pub mp: i32,
    #[serde(skip)]
    pub max_hp: i64,
    #[serde(skip)]
    pub max_mp: i32,
    #[serde(skip)]
    pub mailbox: mpsc::Sender<Vec<u8>>,
    #[serde(skip)]
    pub avatar: Arc<S_SPAWN_USER>,
    #[serde(skip)]
    pub heading: i16,
    #[serde(skip)]
    pub displayed: BTreeSet<i32>,
    #[serde(skip)]
    pub companion: Option<S_SPAWN_NPC>,
    #[serde(skip)]
    pub displayed_companions: BTreeMap<i32, u64>,
}

fn rounded<S: serde::Serializer>(value: &f32, serializer: S) -> Result<S::Ok, S::Error> {
    serializer.serialize_f32((value * 10.0).round_ties_even() / 10.0)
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

#[derive(Serialize)]
struct Status {
    server: String,
    online: usize,
    players: Vec<Player>,
}

pub fn router(server: Arc<str>, players: Players) -> Router {
    Router::new()
        .route("/api/status", get(status))
        .with_state((server, players))
}

async fn status(State((server, players)): State<(Arc<str>, Players)>) -> Json<Status> {
    let players: Vec<_> = players.lock().unwrap().players.values().cloned().collect();
    Json(Status {
        server: server.to_string(),
        online: players.len(),
        players,
    })
}
