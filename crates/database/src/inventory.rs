// SPDX-License-Identifier: AGPL-3.0-only

use std::collections::{HashMap, HashSet};

use rusqlite::{OptionalExtension, Result, Row, TransactionBehavior, params};

use crate::Store;

#[derive(Clone, Copy, PartialEq, Eq)]
#[repr(u32)]
pub enum Container {
    Inventory = 0,
    Vault = 100,
    Equipment = 14,
}

impl Container {
    pub fn from_wire(id: u32) -> Option<Self> {
        match id {
            0 => Some(Self::Inventory),
            100 => Some(Self::Vault),
            14 => Some(Self::Equipment),
            _ => None,
        }
    }

    pub fn capacity(self) -> u32 {
        match self {
            Self::Inventory => 72,
            Self::Equipment => 24,
            Self::Vault => 100,
        }
    }

    fn destination_capacity(self) -> u32 {
        if self == Self::Vault {
            72
        } else {
            self.capacity()
        }
    }
}

#[derive(Clone, Copy)]
pub struct ItemSlot {
    pub container: Container,
    pub slot: u32,
}

pub struct MoveItem {
    pub from: ItemSlot,
    pub to: Container,
    pub destination: Option<u32>,
    pub swap: bool,
    pub expected_id: Option<i64>,
}

pub struct Item {
    pub db_id: i64,
    pub template: u32,
    pub position: ItemSlot,
    pub amount: u32,
    pub enchant: u32,
    pub soulbound: bool,
}

const COLUMNS: &str = "db_id, item_id, container, slot, amount, enchant, soulbound";

fn row_item(row: &Row<'_>) -> Result<Item> {
    let container = Container::from_wire(row.get(2)?).ok_or(rusqlite::Error::InvalidQuery)?;
    Ok(Item {
        db_id: row.get(0)?,
        template: row.get(1)?,
        position: ItemSlot {
            container,
            slot: row.get(3)?,
        },
        amount: row.get(4)?,
        enchant: row.get(5)?,
        soulbound: row.get(6)?,
    })
}

impl Store {
    pub fn items(&self, owner: i32, container: Container) -> Result<Vec<Item>> {
        let mut query = self.connection.prepare_cached(&format!(
            "SELECT {COLUMNS} FROM inventory_items
             WHERE character_id = ?1 AND container = ?2 ORDER BY slot, db_id"
        ))?;
        query
            .query_map(params![owner, container as u32], row_item)?
            .collect()
    }

    pub fn item(&self, owner: i32, id: i64) -> Result<Option<Item>> {
        self.connection
            .query_row(
                &format!(
                    "SELECT {COLUMNS} FROM inventory_items WHERE character_id = ?1 AND db_id = ?2"
                ),
                params![owner, id],
                row_item,
            )
            .optional()
    }

    pub fn money(&self, owner: i32) -> Result<i64> {
        self.connection.query_row(
            "SELECT money FROM characters WHERE id = ?1",
            [owner],
            |row| row.get(0),
        )
    }

    pub fn move_item(&mut self, owner: i32, movement: MoveItem) -> Result<Option<i64>> {
        let MoveItem {
            from,
            to,
            destination,
            swap,
            expected_id,
        } = movement;
        let capacity = to.destination_capacity();
        if from.slot >= from.container.capacity()
            || destination.is_some_and(|slot| slot >= capacity)
        {
            return Ok(None);
        }
        let tx = self
            .connection
            .transaction_with_behavior(TransactionBehavior::Immediate)?;
        let slot_id = |position: ItemSlot| {
            tx.query_row(
                "SELECT db_id FROM inventory_items WHERE character_id=?1 AND container=?2 AND slot=?3
                 ORDER BY db_id LIMIT 1",
                params![owner, position.container as u32, position.slot],
                |row| row.get::<_, i64>(0),
            ).optional()
        };
        let Some(source) = slot_id(from)? else {
            return Ok(None);
        };
        if expected_id.is_some_and(|expected| expected != source) {
            return Ok(None);
        }
        let slot = if let Some(slot) = destination {
            slot
        } else {
            let mut query = tx.prepare_cached(
                "SELECT slot FROM inventory_items WHERE character_id=?1 AND container=?2",
            )?;
            let occupied = query
                .query_map(params![owner, to as u32], |row| row.get(0))?
                .collect::<Result<HashSet<u32>>>()?;
            let Some(slot) = (0..capacity).find(|slot| !occupied.contains(slot)) else {
                return Ok(None);
            };
            slot
        };
        let target = slot_id(ItemSlot {
            container: to,
            slot,
        })?;
        if target == Some(source) {
            return Ok(Some(source));
        }
        if target.is_some() && !swap {
            return Ok(None);
        }
        let update = |id, container: Container, slot| {
            tx.execute(
            "UPDATE inventory_items SET container=?2, slot=?3 WHERE db_id=?1 AND character_id=?4",
            params![id, container as u32, slot, owner],
        )
        };
        update(source, to, slot)?;
        if let Some(target) = target {
            update(target, from.container, from.slot)?;
        }
        tx.commit()?;
        Ok(Some(source))
    }

    pub fn sort_inventory(&mut self, owner: i32, requested: &[(i64, u32)]) -> Result<bool> {
        let targets: HashMap<_, _> = requested.iter().copied().collect();
        let slots: HashSet<_> = targets.values().copied().collect();
        if requested.is_empty()
            || requested.len() != targets.len()
            || slots.len() != targets.len()
            || slots
                .iter()
                .any(|&slot| slot >= Container::Inventory.capacity())
        {
            return Ok(false);
        }

        let tx = self
            .connection
            .transaction_with_behavior(TransactionBehavior::Immediate)?;
        let existing: HashMap<i64, u32> = {
            let mut query = tx.prepare_cached(
                "SELECT db_id, slot FROM inventory_items WHERE character_id=?1 AND container=0",
            )?;
            query
                .query_map([owner], |row| Ok((row.get(0)?, row.get(1)?)))?
                .collect::<Result<_>>()?
        };
        if targets.keys().any(|id| !existing.contains_key(id))
            || existing
                .iter()
                .any(|(id, slot)| !targets.contains_key(id) && slots.contains(slot))
        {
            return Ok(false);
        }
        for (id, slot) in targets {
            tx.execute(
                "UPDATE inventory_items SET slot=?2 WHERE db_id=?1 AND character_id=?3 AND container=0",
                params![id, slot, owner],
            )?;
        }
        tx.commit()?;
        Ok(true)
    }

    pub fn remove_inventory_amount(&mut self, owner: i32, slot: u32, amount: u32) -> Result<bool> {
        if slot >= Container::Inventory.capacity() || amount == 0 {
            return Ok(false);
        }
        let tx = self
            .connection
            .transaction_with_behavior(TransactionBehavior::Immediate)?;
        let existing: Option<(i64, u32)> = tx
            .query_row(
                "SELECT db_id, amount FROM inventory_items
             WHERE character_id=?1 AND container=0 AND slot=?2 ORDER BY db_id LIMIT 1",
                params![owner, slot],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .optional()?;
        let Some((id, current)) = existing else {
            return Ok(false);
        };
        if amount >= current {
            tx.execute("DELETE FROM inventory_items WHERE db_id=?1", [id])?;
        } else {
            tx.execute(
                "UPDATE inventory_items SET amount=?2 WHERE db_id=?1",
                params![id, current - amount],
            )?;
        }
        tx.commit()?;
        Ok(true)
    }
}
