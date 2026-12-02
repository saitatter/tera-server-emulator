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
    if gained_exp > 0 && level < 70 {
        exp = exp.saturating_add(gained_exp);
        while level < 70 {
            let threshold = (500.0 * f64::from(level.max(1)).powf(2.2)).round_ties_even() as i64;
            if exp < threshold {
                break;
            }
            exp -= threshold;
            level += 1;
        }
        if level == 70 {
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
    fn experience_crosses_exact_and_multiple_thresholds() {
        for (gained, level, exp) in [(499, 1, 499), (500, 2, 0), (2800, 3, 3)] {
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
