// SPDX-License-Identifier: AGPL-3.0-only
use axum::{
    Json, Router,
    extract::{Query, State},
    http::StatusCode,
    response::Html,
    routing::{get, post},
};
use serde::{Deserialize, Serialize};
use std::{
    collections::{BTreeMap, BTreeSet},
    sync::{Arc, Mutex},
};
use tera_datacenter::{RuntimeCatalog, ShopCatalogItem};
use tera_protocol::packets::{S_SPAWN_NPC, S_SPAWN_USER};
use tokio::sync::mpsc;

use crate::{lobby::Database, npcs::GOLD_ITEM_ID, social::system_chat};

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

#[derive(Clone)]
pub struct HttpState {
    pub server: Arc<str>,
    pub players: Players,
    pub db: Database,
    pub catalog: Arc<RuntimeCatalog>,
}

#[derive(Deserialize)]
struct ShopQuery {
    category: Option<String>,
    q: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ShopBuyRequest {
    player: String,
    item_id: u32,
    #[serde(default = "default_one")]
    amount: u32,
}

fn default_one() -> u32 {
    1
}

#[derive(Serialize)]
struct ActionResponse {
    ok: bool,
    message: String,
}

#[derive(Deserialize)]
struct GmCommandRequest {
    #[serde(default)]
    player: String,
    command: String,
}

pub fn router(state: HttpState) -> Router {
    Router::new()
        .route("/api/status", get(status))
        .route("/shop", get(shop_page))
        .route("/api/shop/catalog", get(shop_catalog))
        .route("/api/shop/buy", post(shop_buy))
        .route("/api/gm/command", post(gm_command))
        .with_state(state)
}

async fn status(State(state): State<HttpState>) -> Json<Status> {
    let players: Vec<_> = state
        .players
        .lock()
        .unwrap()
        .players
        .values()
        .cloned()
        .collect();
    Json(Status {
        server: state.server.to_string(),
        online: players.len(),
        players,
    })
}

async fn shop_page() -> Html<&'static str> {
    Html(SHOP_HTML)
}

async fn shop_catalog(
    State(state): State<HttpState>,
    Query(query): Query<ShopQuery>,
) -> Json<Vec<ShopCatalogItem>> {
    let cat = query
        .category
        .as_deref()
        .unwrap_or("")
        .trim()
        .to_lowercase();
    let needle = query.q.as_deref().unwrap_or("").trim().to_lowercase();
    let items = state
        .catalog
        .shop_items()
        .iter()
        .filter(|item| {
            (cat.is_empty() || item.shop_category.to_lowercase() == cat)
                && (needle.is_empty()
                    || item.name.to_lowercase().contains(&needle)
                    || item.template_id.to_string().contains(&needle))
        })
        .cloned()
        .collect();
    Json(items)
}

async fn shop_buy(
    State(state): State<HttpState>,
    Json(req): Json<ShopBuyRequest>,
) -> (StatusCode, Json<ActionResponse>) {
    if req.item_id == 0 || req.amount == 0 {
        return (
            StatusCode::BAD_REQUEST,
            Json(ActionResponse {
                ok: false,
                message: "Invalid item or amount.".into(),
            }),
        );
    }
    let Some(target) = find_player(&state.players, &req.player) else {
        return (
            StatusCode::NOT_FOUND,
            Json(ActionResponse {
                ok: false,
                message: format!("Online character '{}' not found.", req.player),
            }),
        );
    };
    let granted =
        state
            .db
            .lock()
            .unwrap()
            .grant_loot(target.id, req.item_id, req.amount, GOLD_ITEM_ID);
    match granted {
        Ok(Some(_)) => {
            if let Ok(frames) = system_chat(&format!(
                "[TERA Shop] Delivered item #{} x{} to {}.",
                req.item_id, req.amount, target.name
            )) {
                for frame in frames {
                    let _ = target.mailbox.try_send(frame);
                }
            }
            (
                StatusCode::OK,
                Json(ActionResponse {
                    ok: true,
                    message: format!("Delivered item #{} x{}.", req.item_id, req.amount),
                }),
            )
        }
        Ok(None) => (
            StatusCode::CONFLICT,
            Json(ActionResponse {
                ok: false,
                message: "Inventory full or item rejected.".into(),
            }),
        ),
        Err(error) => (
            StatusCode::INTERNAL_SERVER_ERROR,
            Json(ActionResponse {
                ok: false,
                message: error.to_string(),
            }),
        ),
    }
}

async fn gm_command(
    State(state): State<HttpState>,
    Json(req): Json<GmCommandRequest>,
) -> (StatusCode, Json<ActionResponse>) {
    let text = req.command.trim();
    let mut parts = text.split_whitespace();
    let Some(cmd) = parts.next() else {
        return (
            StatusCode::BAD_REQUEST,
            Json(ActionResponse {
                ok: false,
                message: "Empty command.".into(),
            }),
        );
    };
    if cmd.eq_ignore_ascii_case("!announce") {
        let message = text[cmd.len()..].trim();
        if message.is_empty() {
            return (
                StatusCode::BAD_REQUEST,
                Json(ActionResponse {
                    ok: false,
                    message: "Usage: !announce <message>".into(),
                }),
            );
        }
        if let Ok(frames) = system_chat(&format!("[GM] {message}")) {
            let online = state.players.lock().unwrap();
            for player in online.players.values() {
                for frame in &frames {
                    let _ = player.mailbox.try_send(frame.clone());
                }
            }
        }
        return (
            StatusCode::OK,
            Json(ActionResponse {
                ok: true,
                message: format!("Announced: {message}"),
            }),
        );
    }

    let target = if req.player.trim().is_empty() {
        state
            .players
            .lock()
            .unwrap()
            .players
            .values()
            .next()
            .cloned()
    } else {
        find_player(&state.players, req.player.trim())
    };
    let Some(target) = target else {
        return (
            StatusCode::NOT_FOUND,
            Json(ActionResponse {
                ok: false,
                message: "No matching online player.".into(),
            }),
        );
    };

    match cmd.to_lowercase().as_str() {
        "!item" => {
            let Some(item_id) = parts.next().and_then(|s| s.parse::<u32>().ok()) else {
                return (
                    StatusCode::BAD_REQUEST,
                    Json(ActionResponse {
                        ok: false,
                        message: "Usage: !item <item_id> [amount]".into(),
                    }),
                );
            };
            let amount = parts
                .next()
                .and_then(|s| s.parse::<u32>().ok())
                .unwrap_or(1);
            match state
                .db
                .lock()
                .unwrap()
                .grant_loot(target.id, item_id, amount, GOLD_ITEM_ID)
            {
                Ok(Some(_)) => (
                    StatusCode::OK,
                    Json(ActionResponse {
                        ok: true,
                        message: format!("Granted item #{item_id} x{amount} to {}.", target.name),
                    }),
                ),
                _ => (
                    StatusCode::CONFLICT,
                    Json(ActionResponse {
                        ok: false,
                        message: "Failed to grant item.".into(),
                    }),
                ),
            }
        }
        "!gold" => {
            let Some(amount) = parts.next().and_then(|s| s.parse::<u32>().ok()) else {
                return (
                    StatusCode::BAD_REQUEST,
                    Json(ActionResponse {
                        ok: false,
                        message: "Usage: !gold <amount>".into(),
                    }),
                );
            };
            match state
                .db
                .lock()
                .unwrap()
                .grant_loot(target.id, GOLD_ITEM_ID, amount, GOLD_ITEM_ID)
            {
                Ok(Some(balance)) => (
                    StatusCode::OK,
                    Json(ActionResponse {
                        ok: true,
                        message: format!(
                            "Granted {amount} copper to {} (total: {balance}).",
                            target.name
                        ),
                    }),
                ),
                _ => (
                    StatusCode::CONFLICT,
                    Json(ActionResponse {
                        ok: false,
                        message: "Failed to grant gold.".into(),
                    }),
                ),
            }
        }
        "!mail" => {
            let item_id = parts
                .next()
                .and_then(|s| s.parse::<u32>().ok())
                .unwrap_or(0);
            let amount = parts
                .next()
                .and_then(|s| s.parse::<u32>().ok())
                .unwrap_or(1);
            let money = parts
                .next()
                .and_then(|s| s.parse::<i64>().ok())
                .unwrap_or(0);
            match state.db.lock().unwrap().create_parcel(
                target.id,
                "GM",
                "GM Delivery",
                "Delivered from GM Console.",
                money,
                item_id,
                amount,
            ) {
                Ok(id) => (
                    StatusCode::OK,
                    Json(ActionResponse {
                        ok: true,
                        message: format!("Sent parcel #{id} to {}.", target.name),
                    }),
                ),
                Err(error) => (
                    StatusCode::INTERNAL_SERVER_ERROR,
                    Json(ActionResponse {
                        ok: false,
                        message: error.to_string(),
                    }),
                ),
            }
        }
        _ => (
            StatusCode::BAD_REQUEST,
            Json(ActionResponse {
                ok: false,
                message: format!("Unsupported GM command: {cmd}"),
            }),
        ),
    }
}

const SHOP_HTML: &str = r#"<!DOCTYPE html>
<html>
<head><meta charset="utf-8"><title>TERA Local Shop</title>
<style>
body{background:#101c26;color:#e8eef2;font-family:Arial,sans-serif;margin:16px}
h1{color:#8be0c8;margin:0 0 12px}
input,button{padding:6px 10px;border-radius:4px;border:1px solid #2b4758;background:#1a2d3a;color:#e8eef2}
button{cursor:pointer;background:#266d5e;border-color:#3a9a84}
table{width:100%;border-collapse:collapse;margin-top:12px}
th,td{border-bottom:1px solid #243b49;padding:6px 8px;text-align:left;font-size:13px}
</style></head>
<body>
<h1>TERA Local Shop</h1>
<div><input id="q" placeholder="Search items..." onkeyup="load()"> <span id="msg"></span></div>
<table><thead><tr><th>ID</th><th>Name</th><th>Category</th><th>Action</th></tr></thead><tbody id="rows"></tbody></table>
<script>
function getParam(k){var m=location.search.match(new RegExp('[?&]'+k+'=([^&]+)'));return m?decodeURIComponent(m[1]):'';}
var player=getParam('player');
function buy(id,amt){
  var x=new XMLHttpRequest();x.open('POST','/api/shop/buy',true);x.setRequestHeader('Content-Type','application/json');
  x.onreadystatechange=function(){if(x.readyState===4){var r=JSON.parse(x.responseText);document.getElementById('msg').innerText=r.message;}};
  x.send(JSON.stringify({player:player,itemId:id,amount:amt||1}));
}
function load(){
  var q=document.getElementById('q').value||'';
  var x=new XMLHttpRequest();x.open('GET','/api/shop/catalog?q='+encodeURIComponent(q),true);
  x.onreadystatechange=function(){if(x.readyState===4&&x.status===200){
    var items=JSON.parse(x.responseText).slice(0,100),h='';
    for(var i=0;i<items.length;i++){var it=items[i];
      h+='<tr><td>'+it.TemplateId+'</td><td>'+it.Name+'</td><td>'+it.ShopCategory+'</td><td><button onclick="buy('+it.TemplateId+','+(it.Amount||1)+')">Claim</button></td></tr>';
    }
    document.getElementById('rows').innerHTML=h;
  }};
  x.send();
}
load();
</script>
</body></html>"#;
