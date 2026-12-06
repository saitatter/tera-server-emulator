// SPDX-License-Identifier: AGPL-3.0-only
//! Skills, abnormalities, crests and equipment upgrades.

use super::*;

impl RuntimeCatalog {
    pub fn upgrade(&self, item: u32) -> Option<UpgradeRule> {
        self.upgrades.get(&item).copied()
    }

    pub fn abnormality_duration(&self, id: u32) -> Option<u64> {
        self.abnormalities
            .get(&id)
            .and_then(|effect| u64::try_from(effect.stats.duration_ms).ok())
            .filter(|&duration| duration > 0)
    }

    pub fn abnormality_stats(&self, id: u32) -> AbnormalityStats {
        let mut stats = self
            .abnormalities
            .get(&id)
            .map_or_else(AbnormalityStats::default, |entry| entry.stats);
        // GF 115.02 catalogs generated before combat speed projection omitted Skirmish Running's stat.
        if id == 90300 && stats.duration_ms > 0 && stats.combat_speed_bonus == 0 {
            stats.combat_speed_bonus = 30;
        }
        stats
    }

    pub fn abnormality_tooltip_values(&self, id: u32) -> &[AbnormalityTooltipValue] {
        self.abnormalities
            .get(&id)
            .map_or(&[], |entry| &entry.tooltip_values)
    }

    pub fn passive_run_speed(&self, skill_id: u64) -> i32 {
        i32::try_from(skill_id)
            .ok()
            .and_then(|id| self.passivities.get(&id))
            .filter(|effect| {
                effect.condition == 0
                    && effect.skill_category.is_none()
                    && effect.r#type == 18
                    && effect.method == 2
            })
            .map_or(0, |effect| effect.value.round_ties_even() as i32)
    }

    pub fn crest_skill_modifiers(
        &self,
        ids: &[i32],
        character_class: i32,
        level: i32,
        categories: &[i32],
    ) -> (f64, i32) {
        let mut available = self.crest_points.range(..=level).next_back().map_or_else(
            || if self.crest_points.is_empty() { 55 } else { 0 },
            |(_, &points)| points,
        );
        let mut cooldown = 1.0;
        let mut mp_delta = 0_i32;
        for crest in ids.iter().filter_map(|id| self.crests.get(id)) {
            if crest.character_class != character_class
                || crest.required_level > level
                || crest.cost_points <= 0
                || crest.cost_points > available
            {
                continue;
            }
            available -= crest.cost_points;
            let Some(effect) = self.passivities.get(&crest.passivity_id).filter(|effect| {
                effect.condition == 0
                    && effect
                        .skill_category
                        .is_some_and(|id| categories.contains(&id))
            }) else {
                continue;
            };
            match (effect.r#type, effect.method) {
                (71, 3) if effect.value > 0.0 && effect.value <= 1.0 => {
                    cooldown *= f64::from(effect.value)
                }
                (72, 2) => {
                    mp_delta = mp_delta.saturating_add(effect.value.round_ties_even() as i32)
                }
                _ => {}
            }
        }
        (cooldown, mp_delta)
    }

    pub fn has_class_skills(&self) -> bool {
        !self.class_skills.is_empty()
    }

    /// Manually learnable class skills for the race and gender, in catalog order.
    pub fn learnable_skills(&self, class: i32, race: i32, gender: i32) -> Vec<LearnableSkill> {
        let mut seen = std::collections::HashSet::new();
        [class, -1]
            .into_iter()
            .filter_map(|class| self.class_skills.get(&class))
            .flatten()
            .filter(|skill| {
                !skill.auto_learn
                    && (skill.race < 0 || skill.race == race)
                    && (skill.gender < 0 || skill.gender == gender)
                    && seen.insert((skill.skill_id, skill.is_active))
            })
            .map(|skill| LearnableSkill {
                skill_id: skill.skill_id,
                is_active: skill.is_active,
                required_level: skill.required_level,
                cost: skill.cost,
                prev_skill_id: skill.prev_skill_id,
            })
            .collect()
    }

    /// Looks up a single manually learnable skill for the character's class, race and gender.
    pub fn skill_learn_entry(
        &self,
        class: i32,
        race: i32,
        gender: i32,
        skill_id: u64,
    ) -> Option<LearnableSkill> {
        [class, -1]
            .into_iter()
            .filter_map(|class| self.class_skills.get(&class))
            .flatten()
            .find(|skill| {
                !skill.auto_learn
                    && skill.skill_id == skill_id
                    && (skill.race < 0 || skill.race == race)
                    && (skill.gender < 0 || skill.gender == gender)
            })
            .map(|skill| LearnableSkill {
                skill_id: skill.skill_id,
                is_active: skill.is_active,
                required_level: skill.required_level,
                cost: skill.cost,
                prev_skill_id: skill.prev_skill_id,
            })
    }

    /// Whether a skill ID is active or passive according to the class skill table.
    pub fn skill_is_active(&self, class: i32, race: i32, gender: i32, skill_id: u64) -> bool {
        [class, -1]
            .into_iter()
            .filter_map(|class| self.class_skills.get(&class))
            .flatten()
            .find(|skill| {
                skill.skill_id == skill_id
                    && (skill.race < 0 || skill.race == race)
                    && (skill.gender < 0 || skill.gender == gender)
            })
            .is_none_or(|skill| skill.is_active)
    }

    pub fn granted_skills(
        &self,
        class: i32,
        level: i32,
        template: u32,
        race: i32,
        gender: i32,
    ) -> Vec<(u64, bool)> {
        let mut seen = std::collections::HashSet::new();
        let skills: Vec<_> = [class, -1]
            .into_iter()
            .filter_map(|class| self.class_skills.get(&class))
            .flatten()
            .filter(|skill| {
                skill.auto_learn
                    && skill.required_level <= level
                    && (skill.race < 0 || skill.race == race)
                    && (skill.gender < 0 || skill.gender == gender)
            })
            .map(|skill| (skill.skill_id, skill.is_active))
            .filter(|&skill| seen.insert(skill))
            .collect();
        let skills = current_ranks(skills);
        if skills.is_empty() {
            self.template_skills
                .get(&template)
                .into_iter()
                .flatten()
                .map(|&id| (id, true))
                .collect()
        } else {
            skills
        }
    }
}
