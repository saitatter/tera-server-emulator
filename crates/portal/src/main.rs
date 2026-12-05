// SPDX-License-Identifier: AGPL-3.0-only
use axum::{Json, Router, extract::State, http::header, routing::get};
use serde_json::{Value, json};
use std::env;
use std::sync::Arc;

struct Server {
    id: i32,
    port: i32,
    host: String,
    name: String,
}

fn xml(value: &str) -> String {
    value
        .replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
        .replace('\'', "&apos;")
}

async fn health(State(server): State<Arc<Server>>) -> Json<Value> {
    Json(json!({"status":"ok","server":server.name}))
}

async fn server_list(
    State(server): State<Arc<Server>>,
) -> ([(header::HeaderName, &'static str); 1], String) {
    let name = xml(&server.name);
    let host = xml(&server.host);
    let body = format!(
        r#"<?xml version="1.0" encoding="utf-8"?>
<serverlist><server><id>{}</id><ip>{host}</ip><port>{}</port>
<category sort="1">PvE</category><name raw_name="{name}">{name}</name>
<crowdness sort="1">Low</crowdness><open sort="1">Low</open>
<permission_mask>0x00000000</permission_mask><server_stat>0x00000001</server_stat>
<popup>Welcome to {name}</popup><language>en</language></server></serverlist>"#,
        server.id, server.port
    );
    (
        [(header::CONTENT_TYPE, "application/xml; charset=utf-8")],
        body,
    )
}

#[tokio::main]
async fn main() -> std::io::Result<()> {
    let server = Server {
        id: env::var("TERA_SERVER_ID")
            .ok()
            .and_then(|s| s.parse().ok())
            .unwrap_or(2800),
        // The game server reads `TERA_PORT`; the portal accepts the same variable so one
        // setting moves both. `TERA_GAME_PORT` stays for a portal fronting another host.
        port: env::var("TERA_GAME_PORT")
            .or_else(|_| env::var("TERA_PORT"))
            .ok()
            .and_then(|s| s.parse().ok())
            .unwrap_or(7801),
        host: env::var("TERA_GAME_HOST").unwrap_or_else(|_| "127.0.0.1".into()),
        name: env::var("TERA_SERVER_NAME").unwrap_or_else(|_| "TeraEmu-115.02".into()),
    };
    let app = Router::new()
        .route("/health", get(health))
        .route("/serverlist.xml", get(server_list))
        .with_state(Arc::new(server));
    let listener = tokio::net::TcpListener::bind("127.0.0.1:8080").await?;
    axum::serve(listener, app).await
}
