// SPDX-License-Identifier: AGPL-3.0-only
use std::{
    io,
    sync::{Arc, Mutex},
};
use tera_database::Store;

pub type Database = Arc<Mutex<Store>>;

pub async fn with_database<T: Send + 'static>(
    db: Database,
    action: impl FnOnce(&mut Store) -> io::Result<T> + Send + 'static,
) -> io::Result<T> {
    tokio::task::spawn_blocking(move || {
        let mut db = db
            .lock()
            .map_err(|_| io::Error::other("database lock poisoned"))?;
        action(&mut db)
    })
    .await
    .map_err(io::Error::other)?
}
