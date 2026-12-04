// SPDX-License-Identifier: AGPL-3.0-only

use std::{
    collections::HashMap,
    time::{Duration, Instant},
};

use tera_datacenter::{NpcAiAction, NpcAiCondition};

use crate::damage::Roll;

use super::SpawnedNpc;

#[derive(Default)]
pub(super) struct CombatAiState {
    pub(super) started: Option<Instant>,
    pub(super) flee_remaining: f32,
    flee_checked: bool,
    work_ready: HashMap<u32, Instant>,
}

impl CombatAiState {
    pub(super) fn reset(&mut self) {
        if self.started.is_some() {
            *self = Self::default();
        }
    }
}

impl SpawnedNpc {
    pub(super) fn combat_attack_range(&self) -> f32 {
        let fallback = self.template.behavior.attack_range.max(60.0);
        self.template
            .behavior
            .combat_ai
            .as_ref()
            .map_or(fallback, |profile| {
                profile
                    .attacks
                    .iter()
                    .map(|work| {
                        let range = match work.action {
                            NpcAiAction::Skill(id) => {
                                skill_range(&self.attack_skills, id, fallback)
                            }
                            NpcAiAction::Flee(_) => fallback,
                        };
                        scaled_range(range, work.distance_rate)
                    })
                    .reduce(f32::max)
                    .unwrap_or(fallback)
            })
    }

    pub(super) fn check_flee(&mut self) {
        if self.combat_ai.flee_checked || self.combat_ai.flee_remaining > 0.0 {
            return;
        }
        if let Some(flee) = self
            .template
            .behavior
            .combat_ai
            .as_ref()
            .and_then(|profile| profile.flee)
            && self.hp as f32 / self.max_hp as f32 <= flee.health_ratio
        {
            self.combat_ai.flee_checked = true;
            if self.wander_rng.unit() < f64::from(flee.probability) {
                self.combat_ai.flee_remaining = flee.distance;
            }
        }
    }

    /// An absent profile uses the general attack rules. A profile that selects no work waits.
    pub(super) fn choose_work(
        &mut self,
        distance: f32,
        now: Instant,
    ) -> Option<Option<NpcAiAction>> {
        let behavior = &self.template.behavior;
        if !behavior.attack_priority.is_empty() || !behavior.attack_phases.is_empty() {
            return None;
        }
        let profile = behavior
            .combat_ai
            .as_ref()
            .filter(|profile| !profile.attacks.is_empty())?;
        let elapsed = now.saturating_duration_since(self.combat_ai.started.unwrap_or(now));
        let health = self.hp as f32 / self.max_hp as f32;
        let fallback = behavior.attack_range.max(60.0);
        let selected = profile.attacks.iter().find(|work| {
            let range = match work.action {
                NpcAiAction::Skill(id) => skill_range(&self.attack_skills, id, fallback),
                NpcAiAction::Flee(_) => fallback,
            };
            distance <= scaled_range(range, work.distance_rate)
                && self
                    .combat_ai
                    .work_ready
                    .get(&work.id)
                    .is_none_or(|&ready| now >= ready)
                && work.conditions.iter().all(|cond| match *cond {
                    NpcAiCondition::CombatTimeBelow(ms) => elapsed < Duration::from_millis(ms),
                    NpcAiCondition::CombatTimeAbove(ms) => elapsed > Duration::from_millis(ms),
                    NpcAiCondition::HealthBelow(ratio) => health < ratio,
                    NpcAiCondition::HealthAbove(ratio) => health > ratio,
                    NpcAiCondition::TargetWithin(radius) => distance <= radius,
                })
                && self.wander_rng.unit() < f64::from(work.probability)
        });
        Some(selected.map(|work| {
            self.combat_ai.work_ready.insert(
                work.id,
                now + Duration::from_millis(u64::from(work.cooldown_ms)),
            );
            work.action
        }))
    }
}

fn skill_range(skills: &[tera_datacenter::NpcAttackSkill], id: u32, fallback: f32) -> f32 {
    skills
        .iter()
        .find(|skill| skill.skill_id == id)
        .map(|skill| skill.attack_range)
        .filter(|&range| range > 0.0)
        .unwrap_or(fallback)
}

fn scaled_range(range: f32, rate: f32) -> f32 {
    if rate > 0.0 { range * rate } else { range }
}
