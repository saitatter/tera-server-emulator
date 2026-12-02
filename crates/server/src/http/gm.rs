// SPDX-License-Identifier: AGPL-3.0-only
use super::{ActionResponse, HttpState};
use crate::{
    npcs::GOLD_ITEM_ID, online::find_player, persistence::with_database, social::system_chat,
};
use axum::{Json, extract::State, http::StatusCode};
use serde::Deserialize;
use std::io;
#[derive(Deserialize)]
pub(super) struct GmCommandRequest {
    #[serde(default)]
    player: String,
    command: String,
}

pub(super) async fn gm_command(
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
            match with_database(state.db.clone(), move |db| {
                db.grant_loot(target.id, item_id, amount, GOLD_ITEM_ID)
                    .map_err(io::Error::other)
            })
            .await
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
            match with_database(state.db.clone(), move |db| {
                db.grant_loot(target.id, GOLD_ITEM_ID, amount, GOLD_ITEM_ID)
                    .map_err(io::Error::other)
            })
            .await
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
            match with_database(state.db.clone(), move |db| {
                db.create_parcel(
                    target.id,
                    "GM",
                    "GM Delivery",
                    "Delivered from GM Console.",
                    money,
                    item_id,
                    amount,
                )
                .map_err(io::Error::other)
            })
            .await
            {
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
