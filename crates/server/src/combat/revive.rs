// SPDX-License-Identifier: AGPL-3.0-only
//! Revive requests.

use super::*;

pub(super) async fn handle_revive(
    db: Database,
    catalog: Arc<RuntimeCatalog>,
    visit: &mut Visit,
    packet: &[u8],
) -> io::Result<Vec<Vec<u8>>> {
    let _req = C_REVIVE_NOW::decode(packet)?;
    let current = visit.vitals();
    if current.hp > 0 {
        return Ok(Vec::new());
    }
    visit.combat.clear_skill_connection();
    // `Revival@recoveryRateHp`: revival restores a fraction of maximum HP.
    let revived_hp = ((current.max_hp as f64) * tera_assets::constant("revival_hp_rate"))
        .round_ties_even()
        .max(1.0) as i64;
    let (hp, mp, max_hp, max_mp) = (
        revived_hp.min(current.max_hp),
        current.max_mp,
        current.max_hp,
        current.max_mp,
    );
    let restored = Vitals {
        hp,
        mp,
        max_hp,
        max_mp,
    };
    let owner = visit.character().Id;
    with_database(db.clone(), move |store| {
        store.save_vitals(owner, hp, mp).map_err(io::Error::other)
    })
    .await?;
    let mut frames = visit.apply_vitals(restored)?;
    let (_, [x, y, z]) = visit.location();
    let life = S_CREATURE_LIFE {
        GameId: visit.game_id(),
        X: x,
        Y: y,
        Z: z,
        Alive: true,
        ..Default::default()
    }
    .encode()?;
    visit.broadcast_space_except(&life);
    frames.push(life);
    frames.push(visit.build_stat_update().encode()?);
    // Every revive follows a death; counting it here keeps the counter in the session.
    frames.extend(
        crate::achievements::record(db, catalog, visit, &[crate::achievements::Event::Death])
            .await?,
    );
    Ok(frames)
}
