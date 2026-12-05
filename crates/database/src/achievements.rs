// SPDX-License-Identifier: AGPL-3.0-only
//! Achievement event counters and accomplished achievements per character.

use std::collections::HashMap;

use rusqlite::{Result, params};

use crate::Store;

impl Store {
    /// Event counters by condition template (kills, deaths, quests, money earned, ...).
    pub fn achievement_counters(&self, owner: i32) -> Result<HashMap<i32, i64>> {
        let mut query = self.connection.prepare_cached(
            "SELECT template_id,value FROM character_achievement_counters WHERE character_id=?1",
        )?;
        query
            .query_map([owner], |row| Ok((row.get(0)?, row.get(1)?)))?
            .collect()
    }

    /// Adds to an event counter and returns its new value.
    pub fn add_achievement_counter(&self, owner: i32, template: i32, amount: i64) -> Result<i64> {
        self.connection.query_row(
            "INSERT INTO character_achievement_counters(character_id,template_id,value)
             VALUES(?1,?2,?3)
             ON CONFLICT(character_id,template_id) DO UPDATE SET value=value+excluded.value
             RETURNING value",
            params![owner, template, amount],
            |row| row.get(0),
        )
    }

    /// Accomplished achievements with their completion time (unix seconds).
    pub fn accomplished_achievements(&self, owner: i32) -> Result<Vec<(i32, i64)>> {
        let mut query = self.connection.prepare_cached(
            "SELECT achievement_id,completion_time FROM character_achievements
             WHERE character_id=?1 ORDER BY achievement_id",
        )?;
        query
            .query_map([owner], |row| Ok((row.get(0)?, row.get(1)?)))?
            .collect()
    }

    /// Records an accomplished achievement; false when it already was.
    pub fn accomplish_achievement(&self, owner: i32, achievement: i32, time: i64) -> Result<bool> {
        Ok(self.connection.execute(
            "INSERT OR IGNORE INTO character_achievements(character_id,achievement_id,completion_time)
             VALUES(?1,?2,?3)",
            params![owner, achievement, time],
        )? == 1)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn counters_add_up_and_achievements_record_once() {
        let store = Store::open(std::path::Path::new(":memory:")).unwrap();
        assert_eq!(store.add_achievement_counter(7, 1009, 2).unwrap(), 2);
        assert_eq!(store.add_achievement_counter(7, 1009, 3).unwrap(), 5);
        assert_eq!(store.achievement_counters(7).unwrap()[&1009], 5);
        assert!(store.achievement_counters(8).unwrap().is_empty());
        assert!(store.accomplish_achievement(7, 19, 100).unwrap());
        assert!(!store.accomplish_achievement(7, 19, 200).unwrap());
        assert_eq!(store.accomplished_achievements(7).unwrap(), [(19, 100)]);
    }
}
