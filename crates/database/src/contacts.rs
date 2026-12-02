// SPDX-License-Identifier: AGPL-3.0-only

use rusqlite::{Result, params};

use crate::Store;

pub struct Contact {
    pub id: u32,
    pub name: String,
}

#[derive(Clone, Copy)]
pub enum ContactList {
    Friends,
    Blocked,
}

impl ContactList {
    fn columns(self) -> (&'static str, &'static str) {
        match self {
            Self::Friends => ("character_friends", "friend_name"),
            Self::Blocked => ("character_blocked_users", "blocked_name"),
        }
    }
}

impl Store {
    pub fn contacts(&self, owner: i32, list: ContactList) -> Result<Vec<Contact>> {
        let (table, name) = list.columns();
        let mut query = self.connection.prepare_cached(&format!(
            "SELECT id, {name} FROM {table} WHERE character_id = ?1 ORDER BY id"
        ))?;
        query
            .query_map([owner], |row| {
                Ok(Contact {
                    id: row.get(0)?,
                    name: row.get(1)?,
                })
            })?
            .collect()
    }

    pub fn add_contact(&mut self, owner: i32, list: ContactList, name: &str) -> Result<u32> {
        let (table, column) = list.columns();
        let name = name.trim();
        let transaction = self.connection.transaction()?;
        transaction.execute(
            &format!(
                "INSERT INTO {table}(character_id, {column}) VALUES (?1, ?2)
                      ON CONFLICT(character_id, {column}) DO NOTHING"
            ),
            params![owner, name],
        )?;
        let id = transaction.query_row(
            &format!("SELECT id FROM {table} WHERE character_id = ?1 AND {column} = ?2"),
            params![owner, name],
            |row| row.get(0),
        )?;
        transaction.commit()?;
        Ok(id)
    }

    pub fn remove_contact(&self, owner: i32, list: ContactList, id: u32) -> Result<bool> {
        let (table, _) = list.columns();
        Ok(self.connection.execute(
            &format!("DELETE FROM {table} WHERE character_id = ?1 AND id = ?2"),
            params![owner, id],
        )? != 0)
    }

    pub fn blocks(&self, owner: i32, sender: &str) -> Result<bool> {
        self.connection.query_row(
            "SELECT EXISTS(SELECT 1 FROM character_blocked_users
                           WHERE character_id = ?1 AND blocked_name = ?2)",
            params![owner, sender.trim()],
            |row| row.get(0),
        )
    }
}
