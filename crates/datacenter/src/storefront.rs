// SPDX-License-Identifier: AGPL-3.0-only

use std::{collections::HashSet, io};

use serde::Deserialize;

#[derive(Clone, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct Storefront {
    #[serde(alias = "name")]
    pub name: String,
    #[serde(alias = "zoneId")]
    zone_id: i32,
    #[serde(alias = "position")]
    position: [f32; 3],
    #[serde(alias = "radius")]
    radius: f32,
    #[serde(alias = "offers")]
    offers: Vec<Offer>,
}

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Offer {
    #[serde(alias = "itemId")]
    item_id: u32,
    #[serde(alias = "buyPrice", default)]
    buy_price: u32,
    #[serde(alias = "sellPrice", default)]
    sell_price: u32,
}

impl Storefront {
    pub(crate) fn validate(&self) -> io::Result<()> {
        let mut ids = HashSet::new();
        if self.name.trim().is_empty()
            || self.name.encode_utf16().count() > 64
            || self.zone_id <= 0
            || !self.radius.is_finite()
            || !(0.0..=1_000_000.0).contains(&self.radius)
            || self.radius == 0.0
            || self
                .position
                .iter()
                .any(|value| !(-1_000_000.0..=1_000_000.0).contains(value))
            || self.offers.is_empty()
            || self.offers.iter().any(|offer| {
                offer.item_id == 0
                    || (offer.buy_price == 0 && offer.sell_price == 0)
                    || !ids.insert(offer.item_id)
            })
        {
            return Err(io::Error::new(
                io::ErrorKind::InvalidData,
                "invalid storefront rule",
            ));
        }
        Ok(())
    }

    pub(crate) fn distance_in_range(&self, zone_id: i32, xyz: [f32; 3]) -> Option<f32> {
        if zone_id != self.zone_id {
            return None;
        }
        let squared_distance = self
            .position
            .into_iter()
            .zip(xyz)
            .map(|(origin, value)| (origin - value).powi(2))
            .sum::<f32>();
        (squared_distance <= self.radius.powi(2)).then_some(squared_distance)
    }

    pub fn in_range(&self, zone_id: i32, xyz: [f32; 3]) -> bool {
        self.distance_in_range(zone_id, xyz).is_some()
    }

    pub fn price(&self, item: u32, buying: bool) -> Option<u32> {
        let offer = self.offers.iter().find(|offer| offer.item_id == item)?;
        let price = if buying {
            offer.buy_price
        } else {
            offer.sell_price
        };
        (price != 0).then_some(price)
    }
}
