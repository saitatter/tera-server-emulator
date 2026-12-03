// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    collections::{BTreeSet, HashMap, hash_map::Entry},
    io,
};

use serde::Serialize;

use crate::{Document, Element, QuestPosition, Value};

use super::{
    fields,
    quests::{Area, Node, pair, position, progress_conditions},
    sheets,
};

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Debug, Serialize)]
#[serde(rename_all = "snake_case")]
pub(super) enum Unresolved {
    InvalidReference,
    TimedObjective,
    ProgressCondition,
    MissingTerritory,
    DuplicateTerritory,
    MissingContinent,
    AmbiguousContinent,
    InvalidTrackerContinent,
    TrackerContinentMismatch,
    UnsupportedFenceHeight,
    InvalidFence,
}

pub(super) struct Geography<'a> {
    doc: &'a Document,
    continents: HashMap<i32, BTreeSet<i32>>,
    territories: HashMap<(i32, i32), Option<Element<'a>>>,
}

impl<'a> Geography<'a> {
    pub(super) fn read(doc: &'a Document) -> io::Result<Self> {
        let mut continents = HashMap::<_, BTreeSet<_>>::new();
        for sheet in sheets(doc, "ContinentData")? {
            for continent in Node::new(doc, sheet).named_children("Continent")? {
                let Some(zone) = continent.number::<i32>("id")?.filter(|&id| id > 0) else {
                    continue;
                };
                for hunting in continent.named_children("HuntingZone")? {
                    if let Some(id) = hunting.number::<i32>("id")?.filter(|&id| id > 0) {
                        continents.entry(id).or_default().insert(zone);
                    }
                }
            }
        }

        let mut territories = HashMap::new();
        for sheet in sheets(doc, "TerritoryData")? {
            let hunting_zone = fields(doc, Some(sheet))?.integer("huntingZoneId", 0);
            if hunting_zone <= 0 {
                continue;
            }
            for group in doc.children(sheet)? {
                if doc.name(group)? != "TerritoryGroup" {
                    continue;
                }
                for list in doc.children(group)? {
                    if doc.name(list)? != "TerritoryList" {
                        continue;
                    }
                    for row in doc.children(list)? {
                        if doc.name(row)? != "Territory" {
                            continue;
                        }
                        let id = fields(doc, Some(row))?.integer("id", 0);
                        if id <= 0 {
                            continue;
                        }
                        match territories.entry((hunting_zone, id)) {
                            Entry::Vacant(entry) => {
                                entry.insert(Some(row));
                            }
                            Entry::Occupied(mut entry) => {
                                entry.insert(None);
                            }
                        }
                    }
                }
            }
        }
        Ok(Self {
            doc,
            continents,
            territories,
        })
    }

    pub(super) fn resolve(
        &self,
        body: Node<'a>,
        header: Node<'a>,
    ) -> io::Result<Result<Area, Unresolved>> {
        let target = body.text("목표지역")?;
        let Some((hunting_zone, territory_id)) =
            pair::<i32, i32>(&target).filter(|&(zone, id)| zone > 0 && id > 0)
        else {
            return Ok(Err(Unresolved::InvalidReference));
        };
        let time_limit = body.text("제한시간")?;
        if !time_limit.trim().is_empty() && pair::<i32, i32>(&time_limit) != Some((0, 0)) {
            return Ok(Err(Unresolved::TimedObjective));
        }
        if progress_conditions(body, false)? {
            return Ok(Err(Unresolved::ProgressCondition));
        }
        let territory = match self.territories.get(&(hunting_zone, territory_id)) {
            Some(Some(row)) => *row,
            Some(None) => return Ok(Err(Unresolved::DuplicateTerritory)),
            None => return Ok(Err(Unresolved::MissingTerritory)),
        };
        let tracker = header.text("ContinentId")?;
        let tracker_zone = match tracker.trim() {
            "" => 0,
            value => match value.parse::<i32>() {
                Ok(id) if id >= 0 => id,
                _ => return Ok(Err(Unresolved::InvalidTrackerContinent)),
            },
        };
        let zone_id = match continent(self.continents.get(&hunting_zone), tracker_zone) {
            Ok(id) => id,
            Err(reason) => return Ok(Err(reason)),
        };
        if !matches!(
            fields(self.doc, Some(territory))?.value("absoluteFenceZ"),
            None | Some(Value::Float(0.0) | Value::Integer(0))
        ) {
            return Ok(Err(Unresolved::UnsupportedFenceHeight));
        }
        let mut fence = Vec::new();
        for node in self.doc.children(territory)? {
            if self.doc.name(node)? == "Fence" {
                let attrs = fields(self.doc, Some(node))?;
                let Some(point) = position(zone_id, attrs.text("pos")) else {
                    return Ok(Err(Unresolved::InvalidFence));
                };
                fence.push(point);
            }
        }
        Ok(area(zone_id, territory_id, fence).ok_or(Unresolved::InvalidFence))
    }
}

fn continent(continents: Option<&BTreeSet<i32>>, tracker_zone: i32) -> Result<i32, Unresolved> {
    let continents = continents.ok_or(Unresolved::MissingContinent)?;
    if tracker_zone > 0 {
        return continents
            .contains(&tracker_zone)
            .then_some(tracker_zone)
            .ok_or(Unresolved::TrackerContinentMismatch);
    }
    if continents.len() == 1 {
        Ok(*continents.first().expect("one continent"))
    } else {
        Err(Unresolved::AmbiguousContinent)
    }
}

fn area(zone_id: i32, territory_id: i32, fence: Vec<QuestPosition>) -> Option<Area> {
    if fence.len() < 3 {
        return None;
    }
    let twice_area: f64 = fence
        .iter()
        .zip(fence.iter().cycle().skip(1))
        .map(|(a, b)| f64::from(a.x) * f64::from(b.y) - f64::from(b.x) * f64::from(a.y))
        .sum();
    if twice_area.abs() <= f64::EPSILON {
        return None;
    }
    let (min, max) = fence
        .iter()
        .fold((f32::INFINITY, f32::NEG_INFINITY), |(min, max), p| {
            (min.min(p.z), max.max(p.z))
        });
    Some(Area {
        zone_id,
        territory_id,
        fence,
        min_z: min - 230.0,
        max_z: max + 200.0,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resolves_only_a_compatible_continent_and_non_degenerate_polygon() {
        let singleton = BTreeSet::from([5]);
        let shared = BTreeSet::from([5, 9827]);
        assert_eq!(continent(Some(&singleton), 0), Ok(5));
        assert_eq!(continent(Some(&shared), 9827), Ok(9827));
        assert_eq!(
            continent(Some(&shared), 7002),
            Err(Unresolved::TrackerContinentMismatch)
        );
        assert_eq!(
            continent(Some(&shared), 0),
            Err(Unresolved::AmbiguousContinent)
        );
        let point = |(x, y, z)| QuestPosition {
            zone_id: 5,
            x,
            y,
            z,
        };
        let valid = [(1.0, 1.0, 5.0), (3.0, 1.0, 20.0), (2.0, 3.0, 15.0)];
        let polygon = area(5, 100, valid.into_iter().map(point).collect()).unwrap();
        assert_eq!((polygon.min_z, polygon.max_z), (-225.0, 220.0));
        let invalid = [(1.0, 1.0, 5.0), (3.0, 3.0, 20.0), (2.0, 2.0, 15.0)];
        assert!(area(5, 100, invalid.into_iter().map(point).collect()).is_none());
    }
}
