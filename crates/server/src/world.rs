// SPDX-License-Identifier: AGPL-3.0-only
use crate::merchant::Merchant;
use crate::{
    actors,
    combat::CombatState,
    companions,
    dialog::Dialogs,
    gathering::Gathering,
    npcs::{WorldSpace, broadcast_npc_viewers, broadcast_space_except},
    online::{Player, Players, WorkEvent, game_id},
    party::Parties,
    persistence::{Database, with_database},
    stats::{CombatStats, IncomingStats, Inputs},
    vitals::Vitals,
    work_objects::WorkObjects,
};
use std::{
    collections::{HashMap, HashSet},
    io,
    sync::Arc,
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};
use tera_database::{Selected, SettingsOwner};
use tera_datacenter::RuntimeCatalog;
use tera_protocol::{
    frame, opcode,
    packets::*,
    wire::{Packet, Record},
};
use tokio::sync::mpsc;

#[derive(Clone, Copy, PartialEq, Eq, Hash)]
pub(crate) enum ItemCooldown {
    Item(u32),
    Group(u32),
}

pub struct Visit {
    db: Database,
    online: Players,
    parties: Parties,
    state: Selected,
    catalog: Arc<RuntimeCatalog>,
    stat_inputs: Inputs,
    entered: bool,
    has_moved: bool,
    mailbox: mpsc::Sender<Vec<u8>>,
    pub inbox: mpsc::Receiver<Vec<u8>>,
    work_mailbox: mpsc::Sender<WorkEvent>,
    pub work_inbox: mpsc::Receiver<WorkEvent>,
    pub hidden_tracked_quests: HashSet<i32>,
    item_cooldowns: HashMap<ItemCooldown, Instant>,
    pub enchant_contract: Option<(i32, u64)>,
    pub merchant: Option<Merchant>,
    pub gathering: Gathering,
    pub(crate) pending_recipe: Option<crate::consumables::PendingRecipe>,
    pub dialogs: Dialogs,
    pub combat: CombatState,
    pub work_objects: WorkObjects,
    pub fallback_usage: Arc<crate::fallbacks::Usage>,
    pub visible_npcs: HashSet<u64>,
    pub(crate) encounter_deadline: Option<tokio::time::Instant>,
    pub mount_id: u32,
    abnormalities: HashMap<u32, tokio::time::Instant>,
    pub companion_tick: Option<tokio::time::Instant>,
    /// GM protection against incoming damage, kept across zone changes.
    damage_guard: crate::online::DamageGuard,
}

impl Drop for Visit {
    fn drop(&mut self) {
        let mut hp = self.state.character.Hp;
        let mut mp = self.state.character.Mp;
        if self.entered {
            self.inbox.close();
            if let Some(player) = self
                .online
                .lock()
                .unwrap()
                .players
                .get(&self.state.character.Id)
            {
                hp = player.hp;
                mp = player.mp;
            }
            self.online.lock().unwrap().remove(self.state.character.Id);
            self.parties
                .lock()
                .unwrap()
                .disconnect(self.state.character.Id);
        }
        if let Ok(mut db) = self.db.lock() {
            if self.entered
                && let Err(e) = db.save_world_state(
                    self.state.character.Id,
                    self.state.xyz,
                    self.state.heading,
                    hp,
                    mp,
                )
            {
                eprintln!("Failed to persist character state: {e}");
            }
            db.release(self.state.character.Id);
        }
    }
}

impl Visit {
    pub async fn select(
        db: Database,
        online: Players,
        parties: Parties,
        fallback_usage: Arc<crate::fallbacks::Usage>,
        catalog: Arc<RuntimeCatalog>,
        account: String,
        packet: &[u8],
    ) -> io::Result<Option<Self>> {
        let id = i32::read(packet, &mut 4)?;
        with_database(db.clone(), move |store| {
            let hidden_tracked_quests =
                store.hidden_tracked_quests(id).map_err(io::Error::other)?;
            let mut state = store.select(&account, id).map_err(io::Error::other)?;
            if let Some(selected) = state.as_mut() {
                store
                    .ensure_starter_items(selected.character.Id)
                    .map_err(io::Error::other)?;
                if selected.character.Equipment == [0; 48] {
                    store
                        .ensure_starter_equipment(selected.character.Id, selected.character.Class)
                        .map_err(io::Error::other)?;
                    if let Some(refreshed) = store
                        .list(&account)
                        .map_err(io::Error::other)?
                        .into_iter()
                        .find(|c| c.Id == selected.character.Id)
                    {
                        selected.character = refreshed;
                    }
                }
            }
            let Some(state) = state else { return Ok(None) };
            let stat_inputs = Inputs::load(store, &catalog, id)?;
            let (mailbox, inbox) = mpsc::channel(64);
            let (work_mailbox, work_inbox) = mpsc::channel(64);
            Ok(Some(Self {
                db,
                online,
                parties,
                state,
                catalog,
                stat_inputs,
                entered: false,
                has_moved: false,
                mailbox,
                inbox,
                work_mailbox,
                work_inbox,
                hidden_tracked_quests,
                item_cooldowns: HashMap::new(),
                enchant_contract: None,
                merchant: None,
                gathering: Gathering::default(),
                pending_recipe: None,
                dialogs: Dialogs::default(),
                combat: CombatState::default(),
                work_objects: WorkObjects::default(),
                fallback_usage,
                visible_npcs: HashSet::new(),
                encounter_deadline: None,
                mount_id: 0,
                abnormalities: HashMap::new(),
                companion_tick: None,
                damage_guard: Default::default(),
            }))
        })
        .await
    }

    fn publish(&self) -> io::Result<()> {
        let [x, y, z] = self.state.xyz;
        let mut online = self.online.lock().unwrap();
        let character = &self.state.character;
        let vitals =
            Vitals::from_saved(character.Class, character.Level, character.Hp, character.Mp);
        let equipment = |index: usize| {
            u32::from_le_bytes(
                character.Equipment[index * 4..index * 4 + 4]
                    .try_into()
                    .unwrap(),
            )
        };
        let style = |index: usize| {
            u32::from_le_bytes(
                character.Styles[index * 4..index * 4 + 4]
                    .try_into()
                    .unwrap(),
            )
        };
        let avatar = S_SPAWN_USER {
            Name: character.Name.clone(),
            Details: character.Details.clone(),
            Shape: character.Shape.clone(),
            PlayerId: character.Id as u32,
            GameId: self.game_id(),
            TemplateId: self.template_id(),
            WalkSpeed: 50,
            RunSpeed: 150,
            Appearance: character.Appearance,
            Appearance2: character.Appearance2,
            Weapon: equipment(0),
            Body: equipment(3),
            Hand: equipment(4),
            Feet: equipment(5),
            Underwear: equipment(9),
            Head: equipment(10),
            Face: equipment(11),
            StyleHead: style(0),
            StyleFace: style(1),
            StyleBack: style(2),
            StyleWeapon: style(3),
            StyleBody: style(4),
            StyleFootprint: style(5),
            WeaponEnchant: character.WeaponEnchant,
            Level: character.Level,
            ..Default::default()
        };
        online.players.insert(
            character.Id,
            Player {
                id: character.Id,
                name: character.Name.clone(),
                zone: self.state.zone,
                level: character.Level,
                x,
                y,
                z,
                class: character.Class,
                race: character.Race,
                gender: character.Gender,
                hp: vitals.hp,
                mp: vitals.mp,
                max_hp: vitals.max_hp,
                max_mp: vitals.max_mp,
                mana: Default::default(),
                incoming_stats: self.incoming_stats(),
                abnormalities: self.abnormalities.clone(),
                mailbox: self.mailbox.clone(),
                work_mailbox: self.work_mailbox.clone(),
                avatar: Arc::new(avatar),
                heading: self.state.heading,
                displayed: Default::default(),
                companion: None,
                displayed_companions: Default::default(),
                pending_quest_share: None,
                visible_npcs: Default::default(),
                damage_guard: self.damage_guard,
            },
        );
        online.reconcile(character.Id, false)
    }

    pub fn sync_online_visible_npcs(&self) {
        if let Some(player) = self
            .online
            .lock()
            .unwrap()
            .players
            .get_mut(&self.state.character.Id)
            && player.visible_npcs != self.visible_npcs
        {
            for id in self.visible_npcs.difference(&player.visible_npcs) {
                eprintln!("[NpcSpawn] Sent gid={id:#x} to character {}", player.id);
            }
            player.visible_npcs.clone_from(&self.visible_npcs);
        }
    }

    pub fn revoke_hidden_npcs(&self) {
        if let Some(player) = self
            .online
            .lock()
            .unwrap()
            .players
            .get_mut(&self.state.character.Id)
        {
            player
                .visible_npcs
                .retain(|id| self.visible_npcs.contains(id));
        }
    }

    pub fn game_id(&self) -> u64 {
        game_id(self.state.character.Id)
    }

    pub fn character(&self) -> &LobbyEntry {
        &self.state.character
    }

    pub fn location(&self) -> (i32, [f32; 3]) {
        (self.state.zone, self.state.xyz)
    }

    pub fn heading(&self) -> i16 {
        self.state.heading
    }

    pub fn apply_progression(
        &mut self,
        progression: tera_database::CharacterProgression,
        gained_exp: i64,
    ) -> io::Result<Vec<Vec<u8>>> {
        let previous_level = self.state.character.Level;
        self.state.character.Level = progression.level;
        self.state.character.Hp = progression.hp;
        self.state.character.Mp = progression.mp;
        self.state.exp = progression.exp;
        let vitals = self.vitals();
        if let Some(player) = self
            .online
            .lock()
            .unwrap()
            .players
            .get_mut(&self.character().Id)
        {
            player.level = progression.level;
            player.hp = vitals.hp;
            player.mp = vitals.mp;
            player.max_hp = vitals.max_hp;
            player.max_mp = vitals.max_mp;
            std::sync::Arc::make_mut(&mut player.avatar).Level = progression.level;
        }
        let level = progression.level.clamp(1, tera_assets::max_level());
        let mut frames = vec![
            S_PLAYER_CHANGE_EXP {
                GainedTotalExp: gained_exp,
                TotalExp: progression.exp,
                LevelExp: 0,
                NextLevelExp: tera_assets::exp_to_next(level).unwrap_or(0),
                ..Default::default()
            }
            .encode()?,
        ];
        if progression.level > previous_level {
            let levelup = S_USER_LEVELUP {
                GameId: self.game_id(),
                Level: progression.level,
            }
            .encode()?;
            frames.push(levelup.clone());
            let online = self.online.lock().unwrap();
            if let Some(player) = online.players.get(&self.character().Id) {
                for peer in online
                    .players
                    .values()
                    .filter(|peer| peer.id != player.id && peer.displayed.contains(&player.id))
                {
                    let _ = peer.mailbox.try_send(levelup.clone());
                }
            }
            drop(online);
            frames.push(self.build_stat_update().encode()?);
        }
        Ok(frames)
    }

    pub fn set_companion(&mut self, companion: Option<S_SPAWN_NPC>) -> io::Result<Vec<Vec<u8>>> {
        let owner = self.character().Id;
        let mut online = self.online.lock().unwrap();
        let Some(player) = online.players.get_mut(&owner) else {
            return Ok(Vec::new());
        };
        let mut frames = Vec::new();
        if let Some(previous) = &player.companion {
            frames.push(actors::despawn(previous).encode()?);
        }
        if let Some(actor) = &companion {
            frames.push(actor.encode()?);
        }
        player.companion = companion;
        self.companion_tick = None;
        online.reconcile_companions(owner)?;
        Ok(frames)
    }

    pub fn move_companion(&mut self) -> io::Result<Vec<Vec<u8>>> {
        let frame = companions::follow(&mut self.online.lock().unwrap(), self.character().Id)?;
        self.companion_tick = frame.as_ref().map(|_| companions::next_tick());
        Ok(frame.into_iter().collect())
    }

    pub fn schedule_companion(&mut self) {
        if self.companion_tick.is_none()
            && self
                .online
                .lock()
                .unwrap()
                .players
                .get(&self.character().Id)
                .is_some_and(|player| player.companion.is_some())
        {
            self.companion_tick = Some(companions::next_tick());
        }
    }

    pub fn publish_equipment(&self, appearance: S_USER_EXTERNAL_CHANGE) -> io::Result<Vec<u8>> {
        self.online
            .lock()
            .unwrap()
            .equipment(self.character().Id, appearance)
    }

    pub(crate) fn combat_stats(&self) -> CombatStats {
        let mut stats = CombatStats {
            gear: self.stat_inputs.gear,
            ..CombatStats::default()
        };
        let now = tokio::time::Instant::now();
        for (&id, &deadline) in &self.abnormalities {
            if deadline > now {
                let effect = self.catalog.abnormality_stats(id);
                stats.power_bonus = stats.power_bonus.saturating_add(effect.power_bonus);
                stats.endurance_bonus =
                    stats.endurance_bonus.saturating_add(effect.endurance_bonus);
            }
        }
        stats
    }

    pub(crate) fn crest_skill_modifiers(&self, categories: &[i32]) -> (f64, i32) {
        self.catalog.crest_skill_modifiers(
            &self.stat_inputs.crests,
            self.character().Class,
            self.character().Level,
            categories,
        )
    }

    pub(crate) async fn refresh_stat_inputs(&mut self) -> io::Result<()> {
        let owner = self.character().Id;
        let catalog = self.catalog.clone();
        self.stat_inputs = with_database(self.db.clone(), move |store| {
            Inputs::load(store, &catalog, owner)
        })
        .await?;
        self.sync_combat_stats();
        Ok(())
    }

    fn sync_combat_stats(&self) {
        let stats = self.incoming_stats();
        if let Some(player) = self
            .online
            .lock()
            .unwrap()
            .players
            .get_mut(&self.character().Id)
        {
            player.incoming_stats = stats;
        }
    }

    fn incoming_stats(&self) -> IncomingStats {
        IncomingStats {
            gear_defense: self.stat_inputs.gear.defense,
            endurance: self
                .abnormalities
                .iter()
                .filter_map(|(&id, &until)| {
                    let delta = self.catalog.abnormality_stats(id).endurance_bonus;
                    (delta != 0).then_some((until, delta))
                })
                .collect(),
        }
    }

    pub(crate) fn combat_speed_bonus(&self) -> i32 {
        if !self.combat.in_combat() {
            return 0;
        }
        let now = tokio::time::Instant::now();
        self.abnormalities
            .iter()
            .filter(|(_, deadline)| **deadline > now)
            .fold(0_i32, |speed, (&id, _)| {
                speed.saturating_add(self.catalog.abnormality_stats(id).combat_speed_bonus)
            })
    }

    pub fn build_stat_update(&self) -> S_PLAYER_STAT_UPDATE {
        let vitals = self.vitals();
        let level = self.character().Level.max(1);
        let power = 50 + level * 2;
        let endurance = 50 + level * 2;
        let stats = self.combat_stats();
        let atk_min = (80 + level * 25).saturating_add(stats.gear.min_atk);
        let atk_max = (120 + level * 35)
            .saturating_add(stats.gear.max_atk)
            .max(atk_min);
        let def = (80 + level * 15).saturating_add(stats.gear.defense);
        let character = self.character();
        let passive_speed = self
            .catalog
            .granted_skills(
                character.Class,
                level,
                self.template_id(),
                character.Race,
                character.Gender,
            )
            .into_iter()
            .filter(|&(_, active)| !active)
            .fold(0_i32, |speed, (id, _)| {
                speed.saturating_add(self.catalog.passive_run_speed(id))
            });
        let now = tokio::time::Instant::now();
        let speed = self
            .abnormalities
            .iter()
            .filter(|(_, deadline)| **deadline > now)
            .fold(passive_speed, |speed, (&id, _)| {
                speed.saturating_add(self.catalog.abnormality_stats(id).speed_bonus)
            });
        let speed = speed
            .saturating_add(self.combat_speed_bonus())
            .saturating_add(if self.mount_id != 0 { 130 } else { 0 });
        S_PLAYER_STAT_UPDATE {
            Hp: vitals.hp,
            Mp: vitals.mp,
            MaxHp: vitals.max_hp,
            MaxMp: vitals.max_mp,
            Power: power,
            Endurance: endurance,
            PowerBonus: stats.power_bonus,
            EnduranceBonus: stats.endurance_bonus,
            ImpactFactor: 50_i32.saturating_add(stats.gear.impact),
            BalanceFactor: 50_i32.saturating_add(stats.gear.balance),
            TotalAttack: atk_max,
            TotalDefense: def,
            AttackMin: atk_min,
            AttackMax: atk_max,
            AttackPhysicalMin: atk_min,
            AttackPhysicalMax: atk_max,
            AttackMagicalMin: atk_min,
            AttackMagicalMax: atk_max,
            Defense: def,
            DefensePhysical: def,
            DefenseMagical: def,
            RunSpeedBonus: speed.clamp(i32::from(i16::MIN), i32::from(i16::MAX)) as i16,
            Level: level as u16,
            TrueLevel: level,
            Alive: vitals.hp > 0,
            Condition: 120,
            ConditionMax: 120,
            Stamina: self.stamina().0,
            StaminaMax: self.stamina().1,
            ItemLevel: self.stat_inputs.item_level,
            ItemLevelInventory: self.stat_inputs.item_level,
            AdventureCoins: 1000,
            AdventureCoinsMax: 1000,
            ..Default::default()
        }
    }

    pub fn initial_vitals_packets(&self) -> io::Result<Vec<Vec<u8>>> {
        let vitals = self.vitals();
        let now = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map_or(0, |d| d.as_secs() as i64);
        Ok(vec![
            frame(opcode::S_SERVER_TIME, &now.to_le_bytes())?,
            frame(opcode::S_GUARD_PK_POLICY, &[1])?,
            self.build_stat_update().encode()?,
            S_PLAYER_CHANGE_STAMINA {
                Current: self.stamina().0,
                Max: self.stamina().1,
                ..Default::default()
            }
            .encode()?,
            S_PLAYER_CHANGE_MP {
                Current: vitals.mp,
                Max: vitals.max_mp,
                Diff: 0,
                Type: 0,
                Target: self.game_id(),
                Source: self.game_id(),
            }
            .encode()?,
        ])
    }

    pub fn vitals(&self) -> Vitals {
        let c = self.character();
        if self.entered
            && let Some(player) = self.online.lock().unwrap().players.get(&c.Id)
        {
            return Vitals {
                hp: player.hp,
                max_hp: player.max_hp,
                mp: player.mp,
                max_mp: player.max_mp,
            };
        }
        Vitals::from_saved(c.Class, c.Level, c.Hp, c.Mp)
    }

    pub fn world_space(&self) -> WorldSpace {
        WorldSpace::for_player(
            &self.online.lock().unwrap(),
            self.state.zone,
            self.character().Id,
        )
    }

    /// Whether the living player with `target` game ID shares this player's world space.
    pub fn sees_player(&self, target: u64) -> bool {
        let online = self.online.lock().unwrap();
        let space = WorldSpace::for_player(&online, self.state.zone, self.character().Id);
        online.players.values().any(|player| {
            game_id(player.id) == target
                && player.hp > 0
                && space.contains_player(player.id, player.zone)
        })
    }

    pub fn broadcast_space_except(&self, frame: &[u8]) {
        let online = self.online.lock().unwrap();
        let space = WorldSpace::for_player(&online, self.state.zone, self.character().Id);
        broadcast_space_except(&online, space, self.character().Id, frame);
    }

    pub fn broadcast_npc_viewers(&self, npc_id: u64, frame: &[u8]) {
        let online = self.online.lock().unwrap();
        let owner = self.character().Id;
        let space = WorldSpace::for_player(&online, self.state.zone, owner);
        broadcast_npc_viewers(&online, space, npc_id, Some(owner), frame);
    }

    pub fn notify_work_peers(&self, event: impl Fn(&Player) -> Option<WorkEvent>) {
        let online = self.online.lock().unwrap();
        let Some(player) = online.players.get(&self.character().Id) else {
            return;
        };
        for peer in online.players.values() {
            if peer.id != player.id
                && online.same_space(peer, player)
                && let Some(message) = event(peer)
            {
                let _ = peer.work_mailbox.try_send(message);
            }
        }
    }

    /// Offers a quest to every other player in this space; returns how many received it.
    pub fn share_quest(&self, quest_id: i32) -> usize {
        let mut online = self.online.lock().unwrap();
        let Some(sharer) = online.players.get(&self.character().Id).cloned() else {
            return 0;
        };
        let peers: Vec<i32> = online
            .players
            .values()
            .filter(|peer| peer.id != sharer.id && online.same_space(peer, &sharer))
            .map(|peer| peer.id)
            .collect();
        for id in &peers {
            if let Some(peer) = online.players.get_mut(id) {
                peer.pending_quest_share = Some(quest_id);
            }
        }
        peers.len()
    }

    /// Removes and returns the quest shared with this player.
    pub fn take_quest_share(&self) -> Option<i32> {
        self.online
            .lock()
            .unwrap()
            .players
            .get_mut(&self.character().Id)
            .and_then(|player| player.pending_quest_share.take())
    }

    pub fn set_action_position(&mut self, xyz: [f32; 3], heading: i16) {
        self.state.xyz = xyz;
        self.state.heading = heading;
        if let Some(player) = self
            .online
            .lock()
            .unwrap()
            .players
            .get_mut(&self.character().Id)
        {
            player.x = xyz[0];
            player.y = xyz[1];
            player.z = xyz[2];
            player.heading = heading;
        }
    }

    pub fn teleport_to(
        &mut self,
        zone: i32,
        xyz: [f32; 3],
        heading: i16,
    ) -> io::Result<Vec<Vec<u8>>> {
        self.combat.clear_skill_connection();
        if self.entered {
            self.online.lock().unwrap().remove(self.character().Id);
        }
        self.entered = false;
        (self.work_mailbox, self.work_inbox) = mpsc::channel(64);
        self.has_moved = false;
        self.state.zone = zone;
        self.state.xyz = xyz;
        self.state.heading = heading;
        self.work_objects.clear();
        self.pending_recipe = None;
        self.visible_npcs.clear();
        self.encounter_deadline = None;
        Ok(vec![
            S_LOAD_TOPO {
                Zone: zone,
                X: xyz[0],
                Y: xyz[1],
                Z: xyz[2],
                ..Default::default()
            }
            .encode()?,
        ])
    }

    pub fn set_mount(&mut self, vehicle_id: u32, skill_id: u32) -> io::Result<Vec<Vec<u8>>> {
        if self.mount_id == vehicle_id {
            return Ok(Vec::new());
        }
        self.mount_id = vehicle_id;
        let frame = if vehicle_id == 0 {
            S_UNMOUNT_VEHICLE {
                GameId: self.game_id(),
                Skill: skill_id,
            }
            .encode()?
        } else {
            S_MOUNT_VEHICLE {
                GameId: self.game_id(),
                Id: vehicle_id,
                Skill: skill_id,
                ..Default::default()
            }
            .encode()?
        };
        self.broadcast_space_except(&frame);
        Ok(vec![frame])
    }

    pub fn apply_abnormality(&mut self, id: u32, duration_ms: u64) -> io::Result<Vec<Vec<u8>>> {
        if id == 0 || duration_ms == 0 {
            return Ok(Vec::new());
        }
        let Some(deadline) =
            tokio::time::Instant::now().checked_add(Duration::from_millis(duration_ms))
        else {
            return Ok(Vec::new());
        };
        let refreshed = self.abnormalities.insert(id, deadline).is_some();
        if let Some(player) = self
            .online
            .lock()
            .unwrap()
            .players
            .get_mut(&self.character().Id)
        {
            player.abnormalities.insert(id, deadline);
        }
        let frame = if refreshed {
            S_ABNORMALITY_REFRESH {
                Target: self.game_id(),
                Id: id,
                Duration: duration_ms as i64,
                ..Default::default()
            }
            .encode()?
        } else {
            S_ABNORMALITY_BEGIN {
                Target: self.game_id(),
                Source: self.game_id(),
                Id: id,
                Duration: duration_ms as i64,
                ..Default::default()
            }
            .encode()?
        };
        self.broadcast_space_except(&frame);
        let effect = self.catalog.abnormality_stats(id);
        if effect.power_bonus != 0
            || effect.endurance_bonus != 0
            || effect.speed_bonus != 0
            || effect.combat_speed_bonus != 0
        {
            self.sync_combat_stats();
            return Ok(vec![frame, self.build_stat_update().encode()?]);
        }
        Ok(vec![frame])
    }

    /// Ends the active abnormalities `which` selects, as if they expired now.
    pub fn end_abnormalities(&mut self, which: impl Fn(u32) -> bool) -> io::Result<Vec<Vec<u8>>> {
        let now = tokio::time::Instant::now();
        let ids: Vec<u32> = self
            .abnormalities
            .keys()
            .copied()
            .filter(|&id| which(id))
            .collect();
        if ids.is_empty() {
            return Ok(Vec::new());
        }
        if let Some(player) = self
            .online
            .lock()
            .unwrap()
            .players
            .get_mut(&self.character().Id)
        {
            for id in &ids {
                player.abnormalities.insert(*id, now);
            }
        }
        for id in ids {
            self.abnormalities.insert(id, now);
        }
        self.expire_abnormalities()
    }

    /// Active abnormalities with their remaining milliseconds.
    pub fn active_abnormalities(&self) -> Vec<(u32, u64)> {
        let now = tokio::time::Instant::now();
        let mut list: Vec<_> = self
            .abnormalities
            .iter()
            .filter(|&(_, &until)| until > now)
            .map(|(&id, &until)| (id, until.duration_since(now).as_millis() as u64))
            .collect();
        list.sort_unstable();
        list
    }

    pub fn damage_guard(&self) -> crate::online::DamageGuard {
        self.damage_guard
    }

    pub fn set_damage_guard(&mut self, guard: crate::online::DamageGuard) {
        self.damage_guard = guard;
        if let Some(player) = self
            .online
            .lock()
            .unwrap()
            .players
            .get_mut(&self.character().Id)
        {
            player.damage_guard = guard;
        }
    }

    /// Names, zones and levels of every online player.
    pub fn online_roster(&self) -> Vec<(String, i32, i32)> {
        self.online
            .lock()
            .unwrap()
            .players
            .values()
            .map(|player| (player.name.clone(), player.zone, player.level))
            .collect()
    }

    /// Queues `frame` for every online player except this one.
    pub fn broadcast_all_except(&self, frame: &[u8]) {
        let online = self.online.lock().unwrap();
        for player in online
            .players
            .values()
            .filter(|player| player.id != self.character().Id)
        {
            let _ = player.mailbox.try_send(frame.to_vec());
        }
    }

    pub fn abnormality_deadline(&self) -> Option<tokio::time::Instant> {
        self.abnormalities.values().copied().min()
    }

    pub fn can_inspect_abnormality(&self, target: u64, id: u32) -> bool {
        let now = tokio::time::Instant::now();
        if target == self.game_id() {
            return self
                .abnormalities
                .get(&id)
                .is_some_and(|&until| now < until);
        }
        let online = self.online.lock().unwrap();
        let Some(player) = online.players.get(&self.character().Id) else {
            return false;
        };
        player.displayed.iter().any(|id_in_view| {
            online.players.get(id_in_view).is_some_and(|peer| {
                peer.game_id() == target
                    && online.same_space(player, peer)
                    && peer
                        .abnormalities
                        .get(&id)
                        .is_some_and(|&until| now < until)
            })
        })
    }

    pub fn expire_abnormalities(&mut self) -> io::Result<Vec<Vec<u8>>> {
        let now = tokio::time::Instant::now();
        let expired: Vec<u32> = self
            .abnormalities
            .iter()
            .filter(|&(_, &until)| until <= now)
            .map(|(&id, _)| id)
            .collect();
        let mut frames = Vec::with_capacity(expired.len());
        let refresh = expired.iter().any(|&id| {
            let effect = self.catalog.abnormality_stats(id);
            effect.power_bonus != 0
                || effect.endurance_bonus != 0
                || effect.speed_bonus != 0
                || effect.combat_speed_bonus != 0
        });
        if !expired.is_empty()
            && let Some(player) = self
                .online
                .lock()
                .unwrap()
                .players
                .get_mut(&self.character().Id)
        {
            player.abnormalities.retain(|_, until| now < *until);
        }
        for id in expired {
            self.abnormalities.remove(&id);
            let frame = S_ABNORMALITY_END {
                Target: self.game_id(),
                Id: id,
            }
            .encode()?;
            self.broadcast_space_except(&frame);
            frames.push(frame);
        }
        if refresh {
            self.sync_combat_stats();
            frames.push(self.build_stat_update().encode()?);
        }
        Ok(frames)
    }

    pub(crate) fn item_ready(&self, item: ItemCooldown) -> bool {
        self.item_cooldowns
            .get(&item)
            .is_none_or(|&until| Instant::now() >= until)
    }

    pub(crate) fn start_item_cooldown(&mut self, item: ItemCooldown, duration: Duration) {
        self.item_cooldowns.insert(item, Instant::now() + duration);
    }

    pub fn apply_vitals(&mut self, vitals: Vitals) -> io::Result<Vec<Vec<u8>>> {
        let previous = self.vitals();
        let id = self.character().Id;
        let game_id = self.game_id();
        self.state.character.Hp = vitals.hp;
        self.state.character.Mp = vitals.mp;
        let mut frames = Vec::new();
        {
            let mut online = self.online.lock().unwrap();
            if let Some(player) = online.players.get_mut(&id) {
                player.hp = vitals.hp;
                if previous.hp > 0 {
                    player
                        .mana
                        .record_gain(player.class, player.mp, vitals.mp, player.max_mp);
                }
                player.mp = vitals.mp;
            }
            if vitals.hp != previous.hp {
                let frame = S_CREATURE_CHANGE_HP {
                    CurHp: vitals.hp,
                    MaxHp: vitals.max_hp,
                    Diff: vitals.hp - previous.hp,
                    Type: 1,
                    Target: game_id,
                    Source: game_id,
                    ..Default::default()
                }
                .encode()?;
                for peer in online
                    .players
                    .values()
                    .filter(|peer| peer.displayed.contains(&id))
                {
                    let _ = peer.mailbox.try_send(frame.clone());
                }
                frames.push(frame);
            }
        }
        self.parties.lock().unwrap().update_vitals(id, &vitals)?;
        frames.push(
            S_PLAYER_CHANGE_MP {
                Current: vitals.mp,
                Max: vitals.max_mp,
                Diff: vitals.mp - previous.mp,
                Type: 1,
                Target: game_id,
                Source: game_id,
            }
            .encode()?,
        );
        Ok(frames)
    }

    /// Class resource pool at the current level (`combat/stamina.tsv`).
    pub fn class_resource(&self) -> Option<tera_assets::ClassResource> {
        let c = self.character();
        tera_assets::class_resource(c.Class, c.Level)
    }

    /// Current and maximum class resource.
    pub fn stamina(&self) -> (i32, i32) {
        self.combat.stamina(self.class_resource())
    }

    pub fn template_id(&self) -> u32 {
        let c = self.character();
        (10000i64
            + (i64::from(c.Race) * 2 + i64::from(c.Gender) + 1) * 100
            + i64::from(c.Class)
            + 1) as u32
    }

    pub fn load(&self) -> io::Result<Vec<Vec<u8>>> {
        let c = &self.state.character;
        let mut equipped = [0; 28];
        for (dest, index) in equipped
            .as_chunks_mut::<4>()
            .0
            .iter_mut()
            .zip([0, 3, 4, 5, 9, 10, 11])
        {
            dest.copy_from_slice(&c.Equipment[index * 4..index * 4 + 4]);
        }
        let [x, y, z] = self.state.xyz;
        let level = c.Level.clamp(1, tera_assets::max_level());
        let login = S_LOGIN {
            Name: c.Name.clone(),
            Details: c.Details.clone(),
            Shape: c.Shape.clone(),
            DbId: c.Id,
            GameId: self.game_id(),
            TemplateId: self.template_id(),
            Equipped: equipped,
            Styles: c.Styles,
            WeaponEnchant: c.WeaponEnchant,
            Appearance: c.Appearance,
            Appearance2: c.Appearance2,
            Level: level as i16,
            Exp: self.state.exp,
            LevelExp: self.state.exp,
            NextLevelExp: tera_assets::exp_to_next(level).unwrap_or(0),
            ServerTime: SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map_err(io::Error::other)?
                .as_secs(),
            ..Default::default()
        };
        Ok(vec![
            S_SELECT_USER::default().encode()?,
            login.encode()?,
            S_LOAD_TOPO {
                Zone: self.state.zone,
                X: x,
                Y: y,
                Z: z,
                ..Default::default()
            }
            .encode()?,
        ])
    }

    pub fn handle(&mut self, code: u16, packet: &[u8]) -> io::Result<Vec<Vec<u8>>> {
        match code {
            opcode::C_LOAD_TOPO_FIN if !self.entered => {
                self.entered = true;
                self.publish()?;
                let [x, y, z] = self.state.xyz;
                Ok(vec![
                    S_SPAWN_ME {
                        GameId: self.game_id(),
                        X: x,
                        Y: y,
                        Z: z,
                        Heading: self.state.heading,
                        ..Default::default()
                    }
                    .encode()?,
                    S_CURRENT_CHANNEL {
                        Zone: self.state.zone,
                        ..Default::default()
                    }
                    .encode()?,
                ])
            }
            opcode::C_PLAYER_LOCATION if self.entered => {
                let request = C_PLAYER_LOCATION::decode(packet)?;
                let xyz = [request.X, request.Y, request.Z];
                let destination = [request.DestX, request.DestY, request.DestZ];
                if xyz
                    .into_iter()
                    .chain(destination)
                    .all(|value| value.abs() <= 1_000_000.0)
                {
                    self.state.xyz = xyz;
                    self.state.heading = request.Heading;
                    let motion = S_USER_LOCATION {
                        GameId: self.game_id(),
                        X: request.X,
                        Y: request.Y,
                        Z: request.Z,
                        Heading: request.Heading,
                        LookDirection: request.LookDirection,
                        DestX: request.DestX,
                        DestY: request.DestY,
                        DestZ: request.DestZ,
                        MoveType: request.MoveType,
                        InShuttle: request.InShuttle != 0,
                        ..Default::default()
                    };
                    self.online.lock().unwrap().movement(
                        self.character().Id,
                        motion,
                        !self.has_moved,
                    )?;
                    self.has_moved = true;
                }
                Ok(vec![])
            }
            opcode::C_PLAYER_FLYING_LOCATION if self.entered => {
                let request = C_PLAYER_FLYING_LOCATION::decode(packet)?;
                let xyz = [request.X, request.Y, request.Z];
                if xyz
                    .iter()
                    .any(|value| !value.is_finite() || value.abs() > 1_000_000.0)
                {
                    return Ok(Vec::new());
                }
                let heading =
                    (request.DirY.atan2(request.DirX) * (32_768.0 / std::f32::consts::PI)) as i16;
                self.set_action_position(xyz, heading);
                let flight = S_USER_FLYING_LOCATION {
                    GameId: self.game_id(),
                    Type: request.Type,
                    X: request.X,
                    Y: request.Y,
                    Z: request.Z,
                    DestX: request.DestX,
                    DestY: request.DestY,
                    DestZ: request.DestZ,
                    ControlX: request.ControlX,
                    ControlY: request.ControlY,
                    ControlZ: request.ControlZ,
                    DirectionX: request.DirX,
                    DirectionY: request.DirY,
                    DirectionZ: request.DirZ,
                    ..Default::default()
                }
                .encode()?;
                self.broadcast_space_except(&flight);
                Ok(Vec::new())
            }
            opcode::C_RETURN_TO_LOBBY => Ok(vec![
                S_PREPARE_RETURN_TO_LOBBY { Time: 0 }.encode()?,
                frame(opcode::S_RETURN_TO_LOBBY, &[])?,
            ]),
            opcode::C_SET_VISIBLE_RANGE if self.entered && packet.len() >= 8 => {
                if let Ok(range) = i32::read(packet, &mut 4) {
                    eprintln!("[World] C_SET_VISIBLE_RANGE range={range}");
                }
                self.online
                    .lock()
                    .unwrap()
                    .reconcile(self.character().Id, true)?;
                Ok(Vec::new())
            }
            opcode::C_SOCIAL if self.entered => {
                let request = C_SOCIAL::decode(packet)?;
                let frame = S_SOCIAL {
                    Target: self.game_id(),
                    Animation: request.Emote,
                    ..Default::default()
                }
                .encode()?;
                let online = self.online.lock().unwrap();
                for peer in online
                    .players
                    .values()
                    .filter(|peer| peer.displayed.contains(&self.character().Id))
                {
                    let _ = peer.mailbox.try_send(frame.clone());
                }
                Ok(vec![frame])
            }
            opcode::C_UNMOUNT_VEHICLE if self.entered => self.set_mount(0, 0),
            _ => Ok(vec![]),
        }
    }

    pub fn entered(&self) -> bool {
        self.entered
    }

    pub async fn load_settings(&self, account: String) -> io::Result<Vec<Vec<u8>>> {
        let character = &self.state.character;
        let id = character.Id;
        let current = VisitedSectionEntry {
            MapId: character.WorldId as u32,
            GuardId: character.GuardId as u32,
            SectionId: character.SectionId as u32,
        };
        with_database(self.db.clone(), move |db| {
            db.visit_section(id, &current).map_err(io::Error::other)?;
            let sections = db.visited_sections(id).map_err(io::Error::other)?;
            let mut replies = vec![S_VISITED_SECTION_LIST { Sections: sections }.encode()?];
            if let Some(data) = db
                .client_settings(SettingsOwner::Account(&account))
                .map_err(io::Error::other)?
                .filter(|data| !data.is_empty())
            {
                replies.push(S_LOAD_CLIENT_ACCOUNT_SETTING { Data: data }.encode()?);
            }
            if let Some(data) = db
                .client_settings(SettingsOwner::Character(id))
                .map_err(io::Error::other)?
                .filter(|data| !data.is_empty())
            {
                replies.push(S_LOAD_CLIENT_USER_SETTING { Data: data }.encode()?);
            }
            Ok(replies)
        })
        .await
    }

    pub async fn save_settings(&self, packet: &[u8]) -> io::Result<()> {
        let id = self.state.character.Id;
        let req = C_SAVE_CLIENT_USER_SETTING::decode(packet)?;
        if req.Data.is_empty() {
            return Ok(());
        }
        with_database(self.db.clone(), move |db| {
            db.save_client_settings(SettingsOwner::Character(id), &req.Data)
                .map_err(io::Error::other)
        })
        .await
    }

    pub async fn visit_section(&self, packet: &[u8]) -> io::Result<Vec<u8>> {
        let req = C_VISIT_NEW_SECTION::decode(packet)?;
        let id = self.state.character.Id;
        with_database(self.db.clone(), move |db| {
            let section = VisitedSectionEntry {
                MapId: req.MapId,
                GuardId: req.GuardId,
                SectionId: req.SectionId,
            };
            let first = db.visit_section(id, &section).map_err(io::Error::other)?;
            S_VISIT_NEW_SECTION {
                IsFirstVisit: first,
                MapId: req.MapId,
                GuardId: req.GuardId,
                SectionId: req.SectionId,
            }
            .encode()
        })
        .await
    }
}
