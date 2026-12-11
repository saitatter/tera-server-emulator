// SPDX-License-Identifier: AGPL-3.0-only
use crate::vitals::Vitals;
use tera_database::CharacterProgression;

pub(crate) fn calculate_progression(
    current: CharacterProgression,
    gained_exp: i64,
    money_delta: i64,
    class: i32,
) -> CharacterProgression {
    let old_level = current.level;
    let mut level = old_level;
    let mut exp = current.exp;
    let max_level = tera_assets::max_level();
    if gained_exp > 0 && level < max_level {
        exp = exp.saturating_add(gained_exp);
        while level < max_level {
            let Some(threshold) = tera_assets::exp_to_next(level.max(1)) else {
                break;
            };
            if exp < threshold {
                break;
            }
            exp -= threshold;
            level += 1;
        }
        if level == max_level {
            exp = 0;
        }
    }
    let vitals = if level > old_level {
        Vitals::from_saved(class, level, 0, i32::MAX)
    } else {
        Vitals::from_saved(class, level, current.hp, current.mp)
    };
    CharacterProgression {
        level,
        exp,
        hp: vitals.hp,
        mp: vitals.mp,
        money: current.money.saturating_add(money_delta).max(0),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn stepstone_kill_and_quest_ledger() {
        // Replay the observed order of awards with recovered base kill values.
        // These totals describe the current model, not verified GF level targets.
        let kill =
            |zone, id, shape, level| tera_assets::monster_exp(zone, id, shape, level).unwrap();
        let mut state = CharacterProgression {
            level: 1,
            exp: 0,
            money: 0,
            hp: 100,
            mp: 50,
        };
        for amount in [
            198,
            kill(599, 124, 301600, 1),
            480,
            kill(827, 5017, 300930, 1),
            1165,
            kill(827, 5019, 300933, 2),
            1507,
            3100,
            1104,
            kill(828, 5006, 301750, 4),
            kill(828, 5011, 300740, 4),
            kill(828, 5000, 300722, 5),
        ] {
            state = calculate_progression(state, amount, 0, 0);
        }
        assert_eq!(tera_assets::cumulative_exp(state.level, state.exp), 11662);
        state = calculate_progression(state, 7892, 0, 0);
        assert_eq!(tera_assets::cumulative_exp(state.level, state.exp), 19554);
    }

    #[test]
    fn experience_crosses_exact_and_multiple_thresholds() {
        let first = tera_assets::exp_to_next(1).unwrap();
        let second = tera_assets::exp_to_next(2).unwrap();
        for (gained, level, exp) in [
            (first - 1, 1, first - 1),
            (first, 2, 0),
            (first + second + 3, 3, 3),
        ] {
            let current = CharacterProgression {
                level: 1,
                exp: 0,
                money: 10,
                hp: 100,
                mp: 50,
            };
            let next = calculate_progression(current, gained, 5, 0);
            assert_eq!((next.level, next.exp, next.money), (level, exp, 15));
            let expected = if level == 1 {
                (100, 50)
            } else {
                tera_database::class_max_vitals(0, level)
            };
            assert_eq!((next.hp, next.mp), expected);
        }
    }
}
