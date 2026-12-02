// SPDX-License-Identifier: AGPL-3.0-only
use axum::{Json, Router, extract::State, routing::get};
use serde::Serialize;
use std::{
    collections::BTreeMap,
    sync::{Arc, Mutex},
};

#[derive(Clone, Serialize)]
pub struct Player {
    pub name: String,
    pub zone: i32,
    pub level: i32,
    pub x: f32,
    pub y: f32,
    pub z: f32,
}

pub type Players = Arc<Mutex<BTreeMap<i32, Player>>>;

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
    let players: Vec<_> = players.lock().unwrap().values().cloned().collect();
    Json(Status {
        server: server.to_string(),
        online: players.len(),
        players,
    })
}
