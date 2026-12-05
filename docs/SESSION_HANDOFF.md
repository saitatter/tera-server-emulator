# Session Handoff

## World content as tracked TSV tables (2026-12-05)

- `data/world_content.local.json` (10.9 MB, local only) is now `assets/world` (645 KB, 25 normalized TSV tables, tracked). Nested objects are dotted columns; every list of objects is a child table with an `@parent` row reference (combat AI profiles → attacks → conditions, quest stages → fences and encounter spawns, work effects → outcomes → spawns). Perception, wandering and combat AI share 629, 603 and 1,007 profiles. JSON remains only for empty lists, `socials` lists and the one config patrol's points. A first draft kept nested lists as JSON cells (95% of the combat AI bytes); the user flagged it and the tables were normalized.
- The importer now writes exact binary32 values with their shortest spelling (`0.8`, not `0.800000011920929`). Every touched field is read as `f32`; the new import equals the previous one at binary32 precision.
- `tera_datacenter::world_tables` writes and reads the tables losslessly; the build script embeds every `assets/world/*.tsv`, so new child tables need no code change. `import-world-content` gained `--tables <dir>`; `world-tables --input <json> --output <dir> [--check]` converts or checks.
- The server applies `config/world_content.json`, then the compiled tables, unless `data/world_content.local.json` exists (it then replaces the tables). The local file was renamed to `data/world_content.local.json.before-tables` so the tracked tables take effect.
- A release server started from an empty directory with only the config and the compiled tables. Unit tests cover child tables, profiles, stale-table removal and unknown sections; the importer test checks `--tables` and `--check`. All 116 workspace tests and Clippy passed.
- Policy: `AGENTS.md` now names `assets/world` next to `assets/game` as curated compact tables.

## World content fully regenerated (2026-12-05)

- The manual edits that only lived in `data/world_content.local.json` moved to `config/world_content.json`: the `599:118` patrol and `appearAfterTask` for the `828:101` phase. The output is now exactly what `import-world-content` produces.
- The importer rejected NPC phases whose hide task targets the NPC itself (hiding at that task's start would block the quest), which left those NPCs visible for good. Such a phase is now kept with `hideAfterTask`, like the Tiaran sapling. Phases rose from 911 to 1,014, including `599:101` in 59909 and `829:104`/`829:109` in 59910. A phase whose NPC is targeted after its hide task stays rejected (`240:1050`). A new importer test covers both cases.
- Full regeneration also adds 70 NPC placements (mainly hunting zones 27 and 827) that the current catalog validates. Report: 1,014 phases, 764 placements, 14,231 random moves, 4,675 combat profiles, 6,959 perception profiles, 261 work headings, 77 movies, 38 teleports, 33 item uses.
- Backups: `data/world_content.local.json.before-full-import` (and the earlier `before-quest-tasks`). The release server started with the new file; all 112 workspace tests and Clippy passed.
- Desktop checks: Stepstone NPC appearances through 59909 and 59910, and NPCs in zones 27 and 827 that were missing before.

## Quest tasks imported from the historical datasheets (2026-12-05)

- `import-world-content` now reads `QuestData/*.quest`. For every GF quest task without a kind, a historical movie, teleport or item-use task becomes an `instanceQuests` stage (`movieId`, `destination` with `arrivalHeading`, `useItemId`). Headings are degrees; the one row with 3640 wraps to 40°. A stage the defaults already define for the task wins.
- On the TW 100.02 datasheets it added 77 movies, 38 teleports and 33 item uses across 96 quests. The hand-written Stepstone stages (59906 tasks 6–7, 59909, 59910, 59911, 59912) were removed from `config/world_content.json`; the import reproduces them.
- The local `data/world_content.local.json` was updated by replacing only `instanceQuests` (backup `data/world_content.local.json.before-quest-tasks`). A full regeneration would drop the hand-written `npcPatrols` and change `npcPhases` (911 → 900) and `npcPlacements` (694 → 764); those differences are unexplained and were left alone.
- An importer integration test covers the three kinds, the heading wrap, an unsupported escort task and a task GF already defines. The release server started with the real catalog and both overlays. All 111 workspace tests and Clippy passed.
- The remaining 278 quests need new task kinds: condition (76), branch (65), PC move (59), visit, hunt, gather and hunt-collect variants GF ships empty, escort (31), dungeon event (29), Dark Rift (25) and smaller types.

## GM command reference and world content scope (2026-12-05)

- The historical GM command reference (in the local server archive, kept out of Git) documents 189 of the catalogued commands. `assets/gm/commands.tsv` gained a `usage` column with their argument syntax, and their summaries now follow the reference.
- Implemented commands follow the reference: `nodie`, `invincible`, `itisagooddaytodie` and `nocool` take `on`/`off` (toggle without), `clear_quest` without an ID forgets every quest, and `teleport <zone> <x> <y> <z>` is implemented (48/513). Chat accepts the historical `/@command` prefix as well as `!command`. Whether the GF client sends `/@` lines as `C_CHAT` or as `C_ADMIN` is unverified; `C_ADMIN` has no schema or handler yet.
- World content: `config/world_content.json` holds hand-checked corrections; `data/world_content.local.json` is generated by `import-world-content` from the historical datasheets (NPC phases, AI, placements, territories, work effects). The importer does not read quest task bodies yet. Of 2,591 GF quests, 426 have tasks GF ships empty while the historical `QuestData/*.quest` defines them: 77 movie, 38 teleport and 33 item-use tasks fit existing task kinds; the rest (condition, branch, PC move, escort, dungeon event and others) need new kinds. Next: import those three kinds for every quest and drop the manual Stepstone entries.

## Stepstone quest gaps: sapling, teleport, movies and item use (2026-12-05)

- Desktop report: after talking to Glennock again at "Pour water on the Tiaran Sapling" (59905 task 2), the sapling vanished. The sapling is NPC `827:233` at the work object's position. The historical row hides it at 59905 task 4, past GF's two tasks; the manual phase in `config/world_content.json` hid it at the start of task 2, the moment it has to be watered. It now hides after task 2 (`hideAfterTask`). The local `data/world_content.local.json` carried the same rule and got the same one-line change (backup `data/world_content.local.json.before-sapling-fix`).
- Desktop report: 59909 "For Anya's Sake" stopped after reading Captain Emun's note. Task 4 is a historical teleport task (zone 5, 29295/12756/-1923, heading 3640 = 20°) that GF stripped to an empty task. A comparison of every Stepstone task against the historical datasheets found six more stripped tasks: movies 3004 and 3005 (59910 tasks 9 and 12), the teleport back to Anya (59910 task 14), movie 3006 (59911 task 3), movie 3003 (59912 task 2) and using item 81258 (59912 task 10). `config/world_content.json` restores all seven; the overlay gained `useItemId` for the last one, with a catalog unit test.
- A character already stuck at 59909 task 4 is teleported and moved to task 5 when the server syncs its work tasks after the restart.
- Desktop checks: Glennock then watering in 59905, the rest of 59909 after Emun's note, and the 59910–59912 movies.

## Hits landed at the start of the attack animation (2026-12-05)

- Desktop report: enemies took damage too early in the attack animation. Every Brawler punch opens with a t=0 impact whose only area has radius 1 (360°, `atk` 0.4), followed by the real hits (for example 170 and 215 ms for Punch I). The server used the skill's overall range (80) for every impact, so the contact entry hit anything in range at the start of the animation.
- Each impact now uses its widest area's radius and angle. The allowance for an explicitly targeted NPC is the area radius capped at 80 instead of a flat 80, so a contact-sized area only reaches targets in contact. NPC body radii are not in the GF DataCenter; the historical server's shape data would refine this.
- A new encrypted test places a target 70 units ahead and checks that its first hit arrives after the delayed impact; it fails with the old logic. All workspace tests and Clippy passed.

## Combo chains reset when the action ends (2026-12-05)

- Desktop report: the Brawler Punch combo continued from the remaining hit after releasing the button for a few seconds. The server kept the previous cast for the longer of its action and its connection abnormality (`10153060`, 3,000 ms from the start of each hit), so category rules still matched after the hit had finished.
- In the historical server, the connect path compares abnormality conditions against the caster's active abnormality list (the same list `FinishAbnormalityOnly` clears). Category conditions belong to the skill that is still playing. The previous cast now expires with its action; abnormality rules keep checking the abnormality directly.
- The connection test now plays an opener with a long connection abnormality, waits for its action to end and checks that the button starts over. It fails with the old window and passes with the new one. All workspace tests and Clippy passed.
- Desktop check: Punch, wait until the hit finishes, Punch again; it should start from the first hit. Holding the button should still chain the four hits.

## Skill window slow at level 70 (2026-12-04)

- After `!level 70` the Brawler's skill window opened very slowly. The level-70 `S_SKILL_LIST` carried 182 entries: `granted_skills` sent every rank of each active skill (`10100` … `11200` are ranks 1–12 of one skill), so 29 active skills became 158 entries.
- An active skill ID is `group × 10000 + rank × 100 + variant`, and a higher rank replaces the lower ones. The catalog now keeps only the highest rank per group and variant; passive IDs (`19100`, `92001`, …) are unchanged. A unit test covers ranks, variants, racial skills and passives.
- The client sends `C_RQ_SKILL_POLISHING_LIST`, `C_RQ_SKILL_POLISHING_EXP_INFO` and `C_CLASS_ENHANCE_SKILL_LIST` at login and on every skill-window open. The server now answers all three with empty state. The GF readers were found through the client's packet handler registrations: the skill advancement list is two linked arrays (skill, option, active; skill, level), as the historical writer builds it; the experience info is three 32-bit values (the third is the level) and three 64-bit values (experience and the previous and current thresholds); the class enhancement list is one linked array of three unnamed 32-bit values. Each reader skips an array whose offset is zero. An encrypted test covers the three replies.
- Desktop check: restart the server, open the skill window on the level-70 character.

## GM commands from the historical console (2026-12-04)

- The user asked for every GM command of the historical server, with a progress category and a category layout like DarkBlood's. The historical WorldServer registers 549 console keywords (548 unique): 534 QA commands and 15 operator commands. `assets/gm/commands.tsv` catalogues all of them in 23 categories with original summaries; 35 diagnostics, anti-cheat and billing commands are out of scope. Nine emulator commands (`!item`, `!gold`, `!mail`, `!mount`, `!buff`, `!companion`, `!passive`, `!announce`, `!complete_quest`) sit in the same file.
- `crates/server/src/gm.rs` runs every command inside the target session. In-game chat lines starting with `!` go there directly. The launcher bridge (`/api/gm/command`) forwards the line to the session through a work event and waits for its reply, so bridge commands now update the live client. Arguments are checked against the catalogued parameters.
- 47 historical commands are implemented: level and experience, HP/MP, invincibility and immortality (`DamageGuard` on the online player, applied to NPC damage), death and resurrection, teleports (saved with the zone), items and money, quest start, task moves, forgetting and forced completion with rewards, skill learning and forgetting, cooldown reset and switch-off, abnormalities, notices, online list and server time. A catalogued command without a handler answers "catalogued but not implemented yet".
- The launcher GM page builds its list from `tera_assets::gm::implemented()` with category titles as headings. All commands use the bridge, including the former chat-only ones.
- `tera-codegen progress` adds a **GM commands** table to the README progress block: 47/513 (9 %). Opcode coverage rose to 259 because the GM handlers build new replies.
- A new encrypted test drives level, quest, death, revive, money and unknown-command paths through chat. All 106 workspace tests, Clippy and the progress check passed.
- Desktop checks: `!level 70` on one character, then relog to character select; the tutorial skip button should appear on the others (see the quest skip entry). Try a launcher command on an online character and an `!invincible` fight.
- Next: NPC spawning, item and inventory commands, then the quest skip handler (`C_JUMP_QUEST`) and its `QuestJumpGroup` data.

## Tutorial quest skip (2026-12-04)

- The GF client offers a quest skip on its own; the server does not add a dialog button for it. GF DataCenter `QuestJumpGroup` has two groups. Group 1 (`groupStringId` 701) lists the Stepstone chain `59901, 59902, 59903, 59904, 59905, 59906, 59909, 59910, 59911, 59912`, and group 2 (702) lists `50501`–`50531`. `StrSheet_Quest` 601 is "Skip this for now", and 602 asks "Do you want to skip {GroupString}? If you've completed all related quests, you'll get your reward. (You'll have then also completed the last quest.)"
- The NPC greeting movie (`VillagerHello`) adds a skip button under a quest row whose fourth field is 1, and the quest tracker has the same button. The client sets that field only when the quest belongs to a jump group and an account flag is on. The `S_GET_USER_LIST` handler clears the flag and sets it when any character entry has `Level >= 70`.
- All local characters are level 1–4, so the button never appears. This is GF behaviour, not a missing field in our `S_DIALOG`.
- Confirming the popup sends `C_JUMP_QUEST` (32970, 8 bytes: header and a 32-bit group ID). The server has no handler yet, and the TW 100.02 server export has none either, so the feature postdates our reference. `S_JUMP_QUEST_RESULT` (50610) is in the opcode map; its client decoder and layout are not mapped yet.
- Open: map the `S_JUMP_QUEST_RESULT` decoder, decide what a skip grants (complete every quest in the group with its rewards, per string 602, and the final destination), then add a handler and an encrypted test. A desktop check needs a level 70 character on the account.

## NPC movement destinations and boss telegraphs (2026-12-04)

- The Argon Predator walk looked broken. The packet trace showed one `S_NPC_LOCATION` every 186–212 ms, each with a 40-unit destination equal to the position after one tick. The client finishes each segment before the next packet arrives, so the run animation kept stopping and restarting. The historical server starts path moves toward a creature or location, so the client receives the destination where the move ends. NPC chase, return, patrol, wander and flee now send that end point (chase: the approach point short of the target). The server position still advances per tick. A new encrypted test checks a chase destination more than 300 units ahead.
- Telegraphs: the Predator's GF skills have no `ShowTargetingList`; each `TargetingList` uses `showHitRange=Auto`, so the client draws hit ranges itself from the skill data when the action stage plays. The session used only `3101`, `3103` and `3105` (the non-enraged series). `3103` arrived with an empty `AnimSeq` list, while the other two carried one sequence. Which attacks lacked a telegraph, and whether the client needs the stage's sequences or target to draw them, needs a desktop observation.
- All 98 workspace tests and Clippy passed. The running desktop server must be restarted to pick up the movement change.

## Boss gauge stack marker is disabled in GF data (2026-12-04)

- Live desktop run: the GF client opened the Argon Predator gauge and received `S_BOSS_GAGE_STACK_INFO` with stacks 10, 9 and 8 as HP fell, yet no `X` marker appeared. The packet trace confirms the layout and values.
- The client routes the stack into its stack weak point controller. That controller forwards a stack to the gauge only when `WeakPointEffectData[@class].WeakPointData@useStackUIOnGage` is true for the local player's class. GF `387463` defines this block only for the Glaiver, with `useStackUIOnGage=false`. No other class has the block, so the GF client never shows the marker, whatever the server sends.
- The GF gauge draws several coloured HP layers only in its infinity mode (`(current % max) / max` with colour cycling and the overlap gauge). A local-player state selects that mode, not boss data or a server packet, and the earlier static reading tied it to a 100,000,000 HP training mode. In normal mode the gauge shows one bar over the whole HP pool. No `BossGage@layer` read exists in this client.
- A live probe on the desktop client confirmed it: the gauge stayed in normal mode, received the server's current HP and 3,900 maximum on every hit, and never reached the stack marker although each hit carried a stack packet. The reference screenshot (`87%`, overlapping purple and orange layers, `X9`) combines the percent text, the colour layers and the marker, which this 115.02 movie never shows together. It is probably from another client build.
- Patch history confirms it. Patch 27.02 (8 July 2014) introduced the layered boss bar with an `X##` marker: 10 layers for solo bosses, 20 below 10 players, 30 for 10 players and above. Patch 107 (25 June 2021) removed the remaining-bar multiplier mark, added a decimal to the percentage, and added the green/red enraged bar, the aggro target name, constant resistances and the next Wrath HP threshold. The GF 115.02 gauge has exactly those later entry points (`SetAggroTarget`, `UpdatePhysicalDefence`, `UpdateMagicalDefence`, `SetNextDangerModeHPInfo`), so the single bar is the intended behaviour of this client. [Patch 27.02](http://tera4you.blogspot.com/2014/07/patch-2702.html) · [Steam announcements](https://store.steampowered.com/news/posts/?feed=steam_community_announcements&appids=212740&appgroupname=Tera&enddate=1628582410)
- The bar-count reading in the previous entry is therefore wrong for this client. The marker belongs to the weak point system, which matches the historical server that filled it from the user's weak point counter. Whether to keep sending the bar count, return to the historical weak point value, or stop sending the packet is open. The `X10` screenshot needs its client version and region before any further change.

## Boss HP bar count (2026-12-04)

- The `X10` beside the Argon Predator gauge is its HP bar count. The historical `BossGage.xml` gives `828:5000` ten bars. The GF DataCenter keeps the boss list but drops `layer`, and the GF UI shows the marker only through `OnGame_GageBoss_SetStack` (marker frame = stack + 1). That call is reached from the client's per-target stack manager, which `S_BOSS_GAGE_STACK_INFO` updates. The official GF server therefore had to send the bar count.
- `assets/game/combat/boss_gauge_layers.tsv` holds 465 bosses with more than one bar, generated by `tera-codegen datasheets`. The other generated tables did not change. Rust sends `S_BOSS_GAGE_STACK_INFO` with the bars left, `ceil(hp × layers / maxHp)`, after each gauge reply and damage update, and 0 on death. The `TERA_BOSS_GAUGE_STACK_TEST` override and its launcher option were removed.
- A unit test covers the rounding (1000/1000 → 10, 900 → 9, 1 → 1, 0 → 0) and bosses without layers. All 97 workspace tests, Clippy and the Release server and launcher builds passed.
- Desktop check: the Argon Predator should show `X10` at full HP and count down every 10 % of HP. If the marker shows one more or one fewer, the client's frame offset differs from the reading above.

## Skill connections and combo chains (2026-12-04)

- The server now resolves connected skills the way the historical server data describes them. A button skill lists `AddConnectSkill` rules that require a category of the skill still playing, and `AddAbnormalityConnectSkill` rules that require an active abnormality on the caster, optionally excluding categories of the previous skill. A `connect` skill with `connectNextSkill` continues only after its rear-cancel time. A `change` button without stages plays its redirect, and the abnormality targets of a change skill map back to its button.
- GF revision `387463` keeps the rule elements and redirect IDs but strips the category lists. `assets/game/combat/skill_connections.tsv` restores them by template, skill, rule kind, rule index and redirect. `skill_connection_effects.tsv` lists the guaranteed on-shot abnormalities that other rules consume, such as the Brawler Quick Dash marker `104100`. The codegen datasheet step produces both tables from the TW 100.02 datasheets.
- The regenerated catalog has 6,645 player skills with connection rules (18,735 category rules and 6,318 abnormality rules), 4,945 `connect` skills and 3,863 connection effects. Validation checked all 28 tables. Only `player_skills.json` changed. The previous catalog is `data/game_data.before-skill-connections`.
- A new encrypted test covers a category chain, an abnormality chain enabled by an on-shot effect, and a stageless change button. All 96 workspace tests passed with one benchmark ignored. Workspace Clippy and the Release server build passed.
- Desktop checks are next: a Warrior Scythe after a category-110 skill should play `40130`, and a Brawler Quick Dash followed by the same key should continue into its follow-up. If the GF client sends the follow-up ID itself, the server accepts it unchanged. Reaction state (grounded knockdown) and the tooltip and death panel checks remain open. [Protocol evidence](PROTOCOL.md#skill-connections-and-combo-chains-2026-12-04)

## GF reaction packets and buff tooltips (2026-12-04)

- Static disassembly of the unpacked GF client identified both reaction position writers. The air-reaction report carries the current behavior ID and three coordinates. The periodic report adds a per-opcode sequence and a checksum before the behavior ID. The generated schemas have byte-level fixtures for both requests.
- The GF skill result decoder reads the reaction flags, position, heading, skill, stage, ID and animation sequences. Its grounded path uses these fields to construct a local action stage. The catalog contains separate grounded and air reaction definitions. The server still needs to select and track an authoritative reaction before accepting a position report.
- The server now answers buff tooltip requests for active effects on the local player or a visible peer. The catalog keeps the effect type and first authored numeric value, which is the form the GF client writes in its local tooltip path. Dynamic values that depend on the target or caster remain open.
- The regenerated catalog contains 18,670 tooltip values. Validation checked all 28 tables and only the abnormalities table differs from the previous catalog. The encrypted fixture checks the returned values and the lack of a reply after expiration. All 95 workspace tests passed with one benchmark ignored.
- Workspace Clippy and the Release build passed. The Release server loaded the installed catalog and answered the status endpoint with a disposable database. The running desktop session held the debug executables open.
- The next step is to populate and validate server-issued reaction state, starting with grounded knockdown. Desktop rendering of the tooltip and death panel remains open. Inventory work follows combat. [Protocol evidence](PROTOCOL.md#quest-branches-and-combat-follow-up)

## Quest branches, objective coverage and revive cancellation (2026-12-04)

- NPC contact picks automatic branches by weight and offers the localized choices for manual branches. The chosen route persists in SQLite. The terminal task supplies the turn-in NPC and reward when paths have separate endings.
- GF revision `387463` preserves branch NPCs and option counts while leaving the option rows empty. The curated numeric table restores compatible links, probabilities and localization keys. The extractor checks the NPC, option count, forward links and supported tasks on every reachable route.
- The local catalog was regenerated after the branch tests and validated across all 28 tables. It contains 84 branch tasks across 79 quests, 313 repeat hunts, 164 gather-and-deliver tasks, 71 use-item conditions, 11 learn-skill conditions and 193 additional NPC visits for granted-item delivery. It withholds 44 branch quests with missing or unsupported routes and ten quests whose required collections have no location in GF. Across 2,591 quests, the number with an unsupported task fell from 1,101 to 467.
- Encrypted tests cover manual and weighted automatic branch choices, stale dialogs, branch-specific turn-in rewards, counted gathering and delivery, consumable use and skill learning. The storage test verifies the repeat hunt limit and reset. The GF desktop still needs to exercise these quest presentations.
- Workspace formatting, Clippy, build and all 94 tests passed, with one benchmark ignored. The release server loaded the installed catalog and answered the status endpoint with a disposable database.
- `C_CANCEL_REVIVE` returns the death panel for a dead character. The encrypted death test checks the reply and a later normal revive. The GF client still needs to verify the panel.
- Next in the requested order are reaction positions and tracked buff tooltip values, then dismantling, warehouse sorting and moves, inventory expansion, presets, binding, combining and repair. See [Reference audit](REFERENCE_AUDIT.md) and [Protocol evidence](PROTOCOL.md#quest-branches-and-combat-follow-up).
- The existing GF client research includes a complete unpacked memory image, symbol and string inventories, the full DataCenter export, and UI script disassembly. Start the reaction and tooltip investigation from the confirmed GF code references to the reaction table and tooltip text. Their network call paths remain to be mapped.

## Reference audit: lock-on, merchant basket, kill counts and hunt-and-deliver quests (2026-12-04)

The user asked to align inventory, questing and combat with the historical server. The findings and the remaining gaps are in [Reference audit](REFERENCE_AUDIT.md).

- **Lock-on:** the server answers `C_CAN_LOCKON_TARGET`, drops targets on cancel, and `C_START_TARGETED_SKILL` hits every accepted target.
- **Merchant:** items can be removed from the buy and sell baskets.
- **Kill quests:** objective progress was capped at 1, so 701 kill tasks needing more kills could not complete. They now count to their required number.
- **Hunt-and-deliver quests:** `사냥전달Task` is supported (kind 11): collect from the listed monsters, then deliver to the NPC. `assets/game/quest/hunt_credit.tsv` restores the per-monster chance that GF strips. Blocked quests dropped from 1,501 to 1,101 of 2,591. The local catalog was rebuilt (previous: `data/game_data.v13c-backup`).
- The Counter crash fix (one entry per animation sequence) is in the same local catalog and still needs a desktop retest.
- Workspace Clippy and 89 tests passed, and the release server was rebuilt.
- Desktop checks: an Archer or Sorcerer lock-on skill on several mobs, removing items from a merchant basket, a kill quest needing several kills, and a hunt-and-deliver quest (for example quest 223) through its delivery.
- Next: repeatable, condition, branch and counted gather quest tasks. Then revive cancellation and reaction positions, then dismantling and warehouse sorting.

## Brawler Counter crash, Quick Dash cooldown, lobby item level, caution `!` and marker timing (2026-12-04)

The user reported five desktop problems with a new Brawler. [Protocol](PROTOCOL.md#change-skills-chain-cooldowns-lobby-item-level-caution-and-marker-windows-2026-12-04)

- **Counter I crashed the client.** The first fix (playing the redirect of the `change` skill `20100`) did not help. A packet trace showed that the client sends `C_PRESS_SKILL` for `20110` itself and exits on our `S_ACTION_STAGE`, which carried one animation sequence while the client's stage has two (start and guard loop). The extractor dropped looping sequences. It now keeps every sequence, and the local catalog was rebuilt (previous: `data/game_data.v13b-backup`). The server-side redirect stays for clients that send `20100`. Desktop retest pending.
- **Quick Dash could be repeated.** `400100` only has `showCoolTime=8000`, and its follow-up `400130` holds the real 8 s cooldown. The catalog gains `ShowCooldownMs` for such chain openers. The local `data/game_data` was rebuilt with only that change, and the previous catalog is `data/game_data.v13a-backup`.
- **Character select showed no item level.** `S_GET_USER_LIST` now fills `ItemLevel`.
- **No `!` over monsters.** Aggressive NPCs now pass through caution before combat, as in the historical peace state.
- **Yellow objective markers came one task early.** Marker phases now appear after their appear task completes. The local `data/world_content.local.json` gained `appearAfterTask` on its 17 marker phases (backup: `data/world_content.before_marker_window.local.json`). Rerunning `import-world-content` gives the same result.
- Workspace formatting, Clippy and all 86 tests passed. The release server was rebuilt. The debug server binary was locked by the running server.
- Desktop checks: Counter I (block stance, then release), Quick Dash twice and then the 8 s cooldown, item level in character select, the `!` before mobs attack, and the root and thorn-bush markers appearing at tasks 2 and 3.

## Launcher options, GM catalog, emu-launcher repository and local-only anchors (2026-12-04)

- The launcher kit now lives in [`saitatter/emu-launcher`](https://github.com/saitatter/emu-launcher) and `tera-launcher` depends on tag `v0.2.0`. For simultaneous local work, use the untracked `.cargo/config.toml` `[patch]` override from that repository's README.
- New Server Options page: the `TERA_*` switches from `catalog.rs`, grouped as world/network, desktop test switches, diagnostics and data paths. The launcher sets each active switch on the local server and removes inactive ones, so the page is authoritative. The News page summarizes the active switches.
- New GM Commands page: searchable catalog, parameter fields with ranges, a command line with `;` macros, pins in `data/gm_pins.json`, a target character picker and a reply log. `!announce`, `!gold`, `!item` and `!mail` go to `/api/gm/command`; `!mount`, `!buff`, `!companion` and `!passive` are chat-only and are copied to the clipboard.
- The DarkBlood repository gained a Rust launcher on the same kit and is moving from Python to Rust.
- Tracked files no longer carry binary addresses or historical server symbol names (AGENTS.md rule); the removed anchors are in `docs/LOCAL_NOTES.md`. Older commits still contain them, and removing them would need a history rewrite with a force push.
- Workspace Clippy and tests passed and the release launcher was rebuilt. Desktop checks remain for the inputs, Server Options with a started server, GM sends to a chosen character, and pins.

## Shared emu-launcher kit and editable launcher fields (2026-12-04)

The user wants the TERA launcher to match the DarkBlood launcher's layout 1:1, with colors exposed as a per-game theme, and a shared Rust launcher named `emu-launcher` for both projects. The comparison found these differences. DarkBlood has a Patches & Hacks tab, a GM command catalog with parameter hints, pins and macros, an updater, release-scoped changelog with commit type badges, and a latency readout. The TERA inputs were read-only text.

- New crates `emu-launcher-core` (configuration, changelog, probes, managed process, `Brand`, `ClientLauncher`) and `emu-launcher-ui` (`Theme`, components, `TextInput`, window shell) contain no TERA code. [Architecture](ARCHITECTURE.md#shared-launcher-kit)
- `tera-launcher` now uses them. Host, port and account are editable. Port accepts digits only and saves on Save Config or Play. Client, client count and language apply immediately. The header pill shows the connect latency and reprobes on click. The client badge opens the executable picker. The changelog shows commit type badges, author and a scrollable page of 15 commits with an elided pager. The garbled bullet and play glyphs are fixed.
- Workspace Clippy and tests passed and the release launcher was built. The debug `tera-launcher.exe` was locked by the running launcher. Desktop checks should cover typing, selection, paste and Tab in the inputs, Save Config, Play with the edited host and port, and the changelog scroll.
- Follow-up: the server options page, GM catalog, separate kit repository and DarkBlood launcher are done; see the entry above.

## Combat AI, mana and quest protocol follow-up (2026-12-04)

- The world-content importer resolves the template or unambiguous territory AI override, then reads the default normal-mode attack tension. Compatible works use ordered probabilities, per-work cooldowns, range rates, simple combat-time and HP conditions, and full-circle target queries. Low-HP flee and active-move work 888 move away from the target. Templates without a compatible damaging work keep the general attack selection. Anger patterns, complex selectors and dungeon-event work still need reconstruction.
- Mana recovery uses the curated `ManaPoint` table. The user heartbeat uses the 1,000 ms inherited world-object default and the class tick cycle. Warrior recovers 10 MP per heartbeat, Sorcerer 60, and Slayer recovers 20 every two heartbeats. Berserker decays by 10 per two heartbeats after an in-world MP gain arms the delay. The source fields are `tickCycle` and signed `effectValue`.
- Kill credit sends `S_UPDATE_QUEST` for the affected quest alongside the journal snapshot. The incremental packet uses the active task, objective counts, remaining targets and a completion flag. The encrypted fixture checks terminal kill credit. Desktop marker removal is pending.
- The Rust server accepts the native mix and execute requests under contract type 33 and keeps the selected item, quest, timer and material transaction bound to that contract. The encrypted fixture checks a wrong contract ID and a successful commit. `TERA_NATIVE_ITEM_MIX_TEST=1` also routes the inventory-click path through the candidate contract start for GF desktop testing.
- Superseded on 2026-12-04: the stack marker shows the boss's remaining HP bars (see the boss gauge entry above). [Protocol](PROTOCOL.md#quest-kill-updates-item-mixing-and-the-boss-counter)
- The local format 13 overlay now includes 4,675 combat AI profiles. An encrypted loopback with the real GF catalog observed Argon Predator choosing imported skill `3101` and returning a stack value of 10 alongside 3,900 HP with the test flag enabled. Workspace formatting, Clippy, build and tests passed, with 48 server tests and one ignored benchmark. The curated mana table matched the generator in check mode.

## Opening quest rules and work-object headings (2026-12-04)

The opening quest and movie now come from the zone's `openingQuests` rule. The checked-in overlay keeps quest `59901` and movie `3001` for fresh characters in zone 5. The world-content importer selects work-object headings only when an authored position matches a single GF position within five units and duplicate rows agree. The server sends the resulting heading in `S_SPAWN_WORKOBJECT`. The import fixture covers a nearby match and an ambiguous heading. [World-content import](ARCHITECTURE.md#world-content-import)

The local overlay import matched 261 work-object headings, including all three placements of Tiaran's Root. The workstation now has format 13 and the rebuilt debug and release server binaries. Both profiles answered a status request using disposable databases. The local overlay retained the configured NPC patrols. Workspace formatting, Clippy, tests and build passed.

A separate two-client encrypted run used the real GF catalog and a disposable SQLite database. The character saved at task 5 received the Argon Predator about one second after entry, with 3,900 HP and movement speeds of 80/200. The character saved at task 4 received no boss during the check. The desktop client still needs to confirm presentation and combat behavior.

## NPC impacts, private encounters, and GF packet compatibility (2026-12-04)

- NPC attacks resolve each authored impact using its own time, hit areas and power. Both the simulation tick and optional deadline scheduler consume impacts in order and discard the remaining hits when the target dies. Chase holds the NPC's elevation while the server has no terrain navigation. NPC action, movement, status and damage frames go to sessions that track the actor.
- The runtime uses `instanceQuests.stages.encounterSpawns`. Stepstone zone `9828` is private, with its configured wave or boss selected by quest `59906`'s current task. The boss waits one second in task 5, and advancing the task removes the previous phase's actors. Reconnect restores the scene from the saved task. The native encounter announcement and desktop timing need confirmation.
- Catalog format 13 carries GF NPC movement speeds, shared consumable cooldown groups and item-mix timing. The export from GF revision `387463` passed checksum and table validation. The release server answered its status endpoint using that catalog and a disposable SQLite database. [Data and fallback audit](GENERALIZATION.md#catalog-format-13)
- Static inspection of the GF damage meter found differences in death/revive and abnormality packets. The corrected layouts and remaining unhandled requests are documented in [Protocol](PROTOCOL.md#npc-encounters-and-damage-meter-compatibility-2026-12-04).
- Workspace formatting, Clippy, build and tests passed. The server suite ran 46 tests, with the benchmark ignored. The live desktop was still using the previous debug executable at the headless check.
- Next desktop checks include the `59906` wave and boss delay, chase height and multi-impact damage, potion group cooldown indicators, work-object cancellation, and the Damage Meter application event log after login, buff and revive. The next protocol investigation is the native boss stack marker, item-mix contract and kill-marker update.

## NPC movement type and leash from the NPC's own position (2026-12-04)

Desktop runs narrowed the Argon Predator problem: it stays visible while it wanders in peace and vanishes as soon as it chases. Our chase and return steps sent `S_NPC_LOCATION` with move type 2. Every historical NPC move (`MoveToCreature`, `MoveToLocation`, `MoveAwayFromCreature`, behaviour ticks) sends type 0, and stops send 7; type 2 never appears. Walks, chases and returns now send 0, and stops or turns in place send 7.

The trace also showed the boss entering combat and dropping its target in the same tick when the player stood at the edge of its 3,000-unit view radius, because the leash measured the player's distance from the spawn. The leash now limits how far the NPC itself strays from its spawn, like the historical `returnDistance`.

The client's own render settings were already at maximum, and memory reads showed the boss object still present while invisible.

Rust formatting, Clippy and all Rust tests passed.


## Login arbiter reply for the damage meter add-on (2026-12-04)

Windows logged `Tera.DamageMeter.API.exe`, the client's bundled add-on, crashing on every login: `S_LOGIN_ARBITER.CreateFromBinaryReader` ran out of data. The server sent five handwritten bytes. The add-on reads `Passed`, `Waiting`, `Result1`, `Result2`, `SubscriptionFeeType`, `PveServer` and `ExpLimitLevel` (19 bytes), so the packet is now a schema packet with those fields. The two client exits during probed sessions left no Windows error report, which points to the client's protection ending the process rather than a crash; the boss probe now uses fewer hooks.


## Critter caution and historical peace wandering (2026-12-04)

The mole `599:124` stands at its TW position (within a few units, same height); its half-buried look is its idle pose. It never showed the grey `!` on approach because ambient spawns skipped perception entirely. Ambient spawns now enter the caution state (`S_NPC_STATUS` 1 toward the player) inside their alert radius, and only aggressive NPCs start a fight. The mole's TW perception gives an alert radius of 250.

The historical mole AI 54 wanders in peace: every 5 s it walks 50 to 150 units inside 200 units of its spawn with probability 0.5, otherwise plays social 2 or 3 with probability 0.3. `import-world-content` now writes `npcRandomMoves` from each template's AI `PeaceState/RandomMove`, preferring the territory row's `ai` and zeroing movement where the row sets `peaceStateNoMoving`. NPCs with a random move use it instead of the synthesized fence patrol. The local content has 14,231 entries; in zone 599, 15 of 71 move.

The interaction volume is the only collision the client builds for Tiaran's Root, which matches the desktop report of a small solid circle.

Rust formatting, Clippy and all Rust tests passed.


## Quest objective markers and the world content import (2026-12-04)

The yellow arrow over Tiaran's Root is not drawn for the work object. TW places a marker NPC `599:205` (race `marker`, shape 730250, 150 units up) at each root, visible from 59901 task 1 through task 2, and `599:196` over the thorn bushes for 59902 tasks 2 to 3. GF keeps both templates but strips their quest phases and lists no spawn for them.

`tera-datacenter import-world-content` now also writes `npcPlacements` for quest-phased NPCs that the client DataCenter does not place, using the historical position, height offset and heading; it found 694. Marker NPCs keep `hideAfterTask`, because the official client shows the root marker while the root is the open objective.

The local `data/world_content.local.json` had been written by the retired C# importer with PascalCase keys, which the Rust loader ignores. Its 828 phases and 6,964 perception profiles were therefore never applied; only the hand-written patrol was. It is now regenerated with the Rust importer (833 phases, 694 placements, 6,964 perception profiles) and keeps the patrol; the old file is `data/world_content.local.pascalcase-backup.json`. Desktop checks should watch for changes in NPC aggression and visibility, since these historical rules now apply for the first time.

Rust formatting, Clippy and all Rust tests passed.


## Moving cancels work object preparation (2026-12-04)

The desktop could keep walking while preparing Tiaran's Root and the interaction still completed. The historical server cancels the preparation and returns the object to ready when the player leaves. Moving more than 10 units from the starting point, or reporting a walk toward a destination more than 10 units away, now ends the preparation with a failed `S_PREPARE_DONE_WORKOBJECT`, sets the object back to ready (state 2) and cancels the social. A headless test covers it. The first desktop run showed why the destination matters: the client reports the start of a walk with an unchanged position, and its next report arrives about 550 ms later, after a 1 s preparation can already have finished.

A live Frida probe confirmed that the client's quest gate for Tiaran's Root returns active at task 2 and its interaction volume turns interactable in range. In TW, `S_QUEST_INFO` dialog entries come from the task's NPC targets looked up in the NPC spawn table, so they do not mark work objects; the yellow arrow is drawn by the client. The client's own `Quest` sheet names object 81809 as the target of 59901 task 2, and `StrSheet_WorkObjectLoc` gives its map positions. The emulator added a `Dialogs` entry with zone and template 0 for work object tasks; it no longer does, matching TW, to check whether that entry suppressed the client's object marker.

The live probe also showed that the type 6 cylinder the client builds for each root is an `S1WorkObjectVolume`, the interaction volume behind the F prompt, created at the TW positions. No `S1WorkObject` code calls `AActor::SetCollision`, and TW has no dynamic geometry for this object. Root collision is therefore a client class default that the server cannot change.

Tiaran's Root still has no collision on the desktop. The client builds a type 6 cylinder (radius 200 for this shape) for every work object, but whether that shape blocks movement is still unknown; the live probe should check it.


## NPC HP from decimal text and critters that fight back (2026-12-04)

GF stores `NpcData Stat@maxHp` as text, often with a fractional part. The extractor parsed it as an integer, so 8,718 templates fell back to 1,000 HP. Values are now parsed as decimals and rounded up: Stepstone critters such as the mole `599:124` have 1 HP, Shadetree monsters 666 to 775, and zone 2 monsters 313 to 3,505. The local `data/game_data` holds the regenerated format 12 catalog; the previous one is `data/game_data.v12a-backup`.

Ambient spawns were treated as fully passive, so hitting a mole never gave it a target and the client showed no aggro marker. The historical mole has `isAggressiveMonster=false` and AI 54, whose combat state attacks with `1101`, idles with `1201` or flees. Ambient NPCs now take the attacker as their target when hit and fight back with their authored skills; only the debug passive list keeps an NPC out of combat. The flee work is not implemented.

A Ninja's basic attack has the same authored power as a Warrior's (8.5 against 8.8), so the low damage the desktop reported came from the 1,000 HP fallback, not the damage formula.

Rust formatting, Clippy and all Rust tests passed. The release server was rebuilt; the debug server binary was locked by the running server.

## NPC visibility follows the historical area-of-interest grid (2026-12-04)

The Argon Predator vanished because the server sent `S_DESPAWN_NPC` while it chased the player at 1,520 units, beyond the fixed 1,500 unit despawn radius. Its home was later about 2,100 units away, so it never respawned. The historical server shares objects across the 3×3 block of 2,048-unit cells around a player, or 5×5 for templates with `isWideBroadcaster`. NPCs now spawn within one cell (2,048) and wide broadcasters within two cells (4,096), with a 512-unit despawn margin. The catalog (format 12) carries `isWideBroadcaster` from `NpcData`; GF marks 3,634 templates, including the Argon Predator. The local `data/game_data` holds format 12; format 11 is kept as `data/game_data.v11-backup`.

Movement and status frames for NPCs still go to every player in the space, including players who cannot see the NPC. This is harmless but differs from the historical area-of-interest broadcast.

A Frida script that logs the client's boss gauge calls and every UI invocation is ready locally for the next desktop session; see `docs/LOCAL_NOTES.md`.

Rust formatting, Clippy and all Rust tests passed. The release server was rebuilt.

## Unpacked client evidence: boss gauge, work objects, item mix (2026-12-04)

An unpacked memory image of the running GF client, with string and DataCenter-query inventories, a full DataCenter XML extraction and all UI movies, now exists locally. Paths and tools are listed only in `docs/LOCAL_NOTES.md`. Static reading of that image gave these results:

- **Boss gauge:** the GF boss gauge reads only `range`, `canDouble`, `eraseWhenDead`, `hideHPBar` and `Effect` from `BossGage`. The UI's colour-layer mode is a fixed 100,000,000 HP training mode, not the normal boss bar. A desktop screenshot of the official server shows `X10` next to a `100%` Argon Predator bar. In the UI that marker can only be the `mStack` element set by `OnGame_GageBoss_SetStack`, and GF defines `S_BOSS_GAGE_STACK_INFO`, which the emulator never sends. The TW server sends it right after `S_BOSS_GAGE_INFO` from its weak point state. A live UI trace must establish the GF value.
- **Quest work objects:** the client treats a work object as active when its `isForQuestId` quest is in the journal and the current `S_QUEST_INFO.Step` lies between `firstTaskId` and `lastTaskId`, or when it has no quest. The emulator already sends the task id as `Step`. The collision cylinder from `WorkObjectShape` is always applied. GF data has no guide effect for work objects, so the yellow arrow must come from another system. It is still unidentified.
- **Needle and Thread:** this `MIX_DISPOSAL` item with `itemMixId 801` must use a merge-item contract (type 33). The client reads the ItemMix progress time, result and materials itself. The emulator's `S_START_PRODUCE` opens the artisan production panel instead. The start packet for contract type 33 is still unknown.

No code changed in this entry.

## Consumable and caster-buff effects from the DataCenter (2026-12-04)

Consumables now use their linked common skill. The skill's `HpDiff`, `MpDiff` and abnormalities replace the hardcoded 50 % HP and MP rule, which had also treated HP potion `6552` as an MP potion. Player skills apply caster abnormalities from `Targeting` areas of type `me` and `abnormalityOnShot`, replacing the Castanic-only Skirmish Running constant. The local `data/game_data` holds catalog format 11. [Audit](GENERALIZATION.md#second-pass-2026-12-04)

No unpacked GF client exists in the reference folder. The packed `TERA.exe` can only be dumped from a running process, which the user has to start on the desktop.

Desktop checks: Minor Recovery Potable restores 2,500 HP, Minor Replenishment Potable 205 MP, and Skirmish Running still gives its speed buff.

Rust formatting, Clippy and all Rust tests passed. A release server started with the format 11 catalog.

## NPC spawn grace and walking leash return (2026-12-04)

With `!passive 828:5000`, the Argon Predator stayed visible while idle and after being attacked. In normal runs it engaged 150 ms after spawning. The boss has a large model, so the likely cause is the client dropping an NPC that moves before its model has loaded. Newly visible NPCs now wait 1.5 s before perceiving players. The run also showed the leash teleporting the boss home and despawning it out of range. NPCs now walk home in the return state. [Protocol](PROTOCOL.md#boss-gauge-root-motion-and-npc-hit-areas-2026-12-04)

Desktop checks: the boss stays visible when it spawns and engages normally (without `!passive`), and it runs back to its spawn when the player leaves its range.

Rust formatting, Clippy and all Rust tests passed.

## Argon Predator rendering experiment (2026-12-04)

The fourth desktop report says the Argon Predator disappears completely, with no nameplate or effects, right after it spawns. The trace shows one `S_SPAWN_NPC`, no despawn, continuous movement toward the player and accepted hits. The client therefore removes or hides an entity it still accepts damage for. Its spawn fields match other NPCs. The boss gets `S_NPC_LOCATION`, `S_NPC_STATUS` 2 and `S_NPC_TARGET_USER` within 4 ms of its spawn because its perception radius covers the player. `TERA_DEBUG_PASSIVE_NPCS=828:5000` keeps it idle so the next desktop run can tell whether the spawn or the immediate engagement hides it. The first attempt still engaged because the launcher had been started before the variable was set, so `!passive 828:5000` now toggles it in game. [Passive NPCs](PROFILING.md#passive-npcs-for-rendering-checks)

## Root motion aimed at the target and boss gauge fields (2026-12-04)

The third trace showed the long jump `1109` carrying the Argon Predator 700 units past the player, then walking back, which looked like the boss vanishing or rendering far away. Forward NPC root motion now stops 40 units short of the target, the shortened distance is sent to the client, and each stage starts where the previous one ended. `S_BOSS_GAGE_INFO` now carries the HP change and the final byte 1, as in the TW sender. GF `BossGage` lacks the historical `layer=10` for this boss, so the segmented bar may not be available in GF. [Protocol](PROTOCOL.md#boss-gauge-root-motion-and-npc-hit-areas-2026-12-04)

Desktop checks: the boss lands next to the player after its jumps, and whether the gauge shows several segments.

Rust formatting, Clippy and all Rust tests passed.

## Back Dash direction and multi-stage NPC skills (2026-12-04)

The second trace showed two problems. The Sorcerer Back Dash `70100` was sent with a zero-length sequence that moved 100 units forward. The Argon Predator vanished after the long jumps `1109` and `1110`, because Rust sent only the take-off stage. Catalog format 10 takes sequence lengths from `AnimationData` clips, makes backward clips (`moveDir` 32767) negative and multiplies root motion by the XY rate. Rust plays every NPC stage. Back Dash is now −200 units over 757 ms, and `1109` lands 700 units away in its second stage. The local `data/game_data` holds format 10. [Protocol](PROTOCOL.md#boss-gauge-root-motion-and-npc-hit-areas-2026-12-04)

Desktop checks: Back Dash for Sorcerer and other classes, and the Argon Predator long jump landing visibly.

Rust formatting, Clippy and all Rust tests passed. A release server started with the format 10 catalog.

## Boss gauge, AnimationData root motion and NPC hit areas (2026-12-04)

The first packet trace from the Argon Predator fight explained three reports. The client requested the boss gauge and got no answer, so the boss showed one HP bar. The boss used only its jump attack `1102`. The client moved it with the animation's root motion, and `S_ACTION_END` 1.5 s before the 5.7 s clip ended snapped it back to the start. No `S_DESPAWN_NPC` was sent.

Fixes:
- Rust answers `C_REQUEST_BOSS_GAGE_INFO`.
- The catalog (format 9) reads `AnimationData` root-motion distances for player and NPC skills.
- NPC attacks move by their root motion and end at the new position.
- Stage durations are no longer clamped to 4 s.
- NPC hits use the authored impact areas.
- NPCs rotate through the skills in range. [Protocol](PROTOCOL.md#boss-gauge-root-motion-and-npc-hit-areas-2026-12-04)

The local `data/game_data` now holds the format 9 catalog, and the format 8 catalog is kept as `data/game_data.v8-backup`.

Still missing compared with the reference server:
- Only the first impact of an NPC attack deals damage.
- NPC skill choice ignores `AIData` conditions.
- `encounterSpawns` are not implemented.
- `S_UPDATE_QUEST` is never sent.
- The item-mix contract, the `type="always"` work objects and the `ManaPoint` MP rules are missing.
- The desktop session sent 12 requests with no route: `C_AVAILABLE_EVENT_MATCHING_LIST`, `C_CLASS_ENHANCE_SKILL_LIST`, `C_CLIENT_LOG`, `C_HARDWARE_INFO`, `C_LOAD_BATTLE_PASS_INFO`, `C_REQUEST_GUILD_PERK_LIST`, `C_REQUEST_SERVANT_ADVENTURE_LIST`, `C_REQUEST_SERVANT_INFO_LIST`, `C_RQ_SKILL_POLISHING_EXP_INFO`, `C_RQ_SKILL_POLISHING_LIST`, `C_TRADE_BROKER_HIGHEST_ITEM_LEVEL` and `C_UPDATE_CONTENTS_PLAYTIME`.

Desktop checks: the boss shows its segmented gauge, its jump lands where the animation ends, it uses several attacks, and stepping out of a telegraph avoids the hit. Player skills now carry `AnimationData` distances in `S_ACTION_STAGE`, so also check that Warrior attacks and the roll still move as before.

Rust formatting, Clippy and all Rust tests passed. A release server started with the format 9 catalog.

## RE display, NPC combat state and packet trace (2026-12-04)

The second desktop report confirmed that RE now drops and that Tiaran's Root can be used. It also listed new problems:
- RE stopping near 90 % and showing `1000/1000` after a roll;
- no arrow or collision on the root;
- an empty panel when using Needle and Thread from the inventory;
- NPC animations and telegraphs that do not match;
- kill-target markers staying on NPCs after the objective;
- no aggro symbol;
- the Tiaran Sapling and the Argon Predator turning invisible.

Fixed:
- `S_PLAYER_CHANGE_STAMINA` carries current, base maximum and maximum bonus. Rust had sent the change as the bonus, which explains the `1000/1000` display after a roll and the ~1,600 maximum that the bar never refilled. Revival now sends the full stat update instead of default RE values. [Protocol](PROTOCOL.md#stepstone-skill-and-interaction-follow-up)
- NPC states are 0 peace, 1 caution, 2 combat, 3 return and 4 dead. Aggressive NPCs without an alert radius never announced state 2, so the client showed no aggro symbol.
- `TERA_PACKET_TRACE_PATH` writes every frame with its canonical opcode name and payload. `tera_protocol::opcode::name` provides the names. [Packet trace](PROFILING.md#packet-trace)

Open, with the evidence so far:
- Needle and Thread: item mixing is a merge-item contract (type 33) in the server data model, while `S_START_PRODUCE` belongs to artisan crafting. The contract payload is unknown.
- Root and sapling: historical data marks both `type="always"` (present for everyone) with a placement heading. The emulator spawns them only during the task window, with heading 0, and removes them on zone change. GF strips the type and the heading. The arrow and collision may depend on this.
- Argon Predator: the server log shows the boss hitting the player after it vanished, so the server kept it while the client hid or lost it. `encounterSpawns` in the world-content overlay (delayed boss spawn at task 5) are not implemented in Rust; the boss comes from the static spawn list.
- Kill-target markers: the client draws them from quest state. Rust never sends `S_UPDATE_QUEST`.
- NPC animations and telegraphs: still uses one random attack and projected impacts.

Next: run one desktop session with `TERA_PACKET_TRACE_PATH=data/packet-trace.tsv` through the sapling, the Argon Predator fight and the kill objective, then read the trace.

Rust formatting, Clippy and all 80 Rust tests passed.

## Work object states, required runtime catalog and MP rules (2026-12-04)

The desktop report found that Tiaran's Root could not be used, that interactive objects had no yellow arrow, and that Evasive Roll could be repeated without limit.

Work object states were swapped on 2026-12-03. State 2 is ready, 1 is preparing and 0 is used. The server had spawned objects in state 0, so the client treated them as used, drew no arrow and sent no `C_PREPARE_WORKOBJECT`. The server now spawns them in state 2 and leaves used scenery in state 0. [Protocol evidence](PROTOCOL.md#stepstone-skill-and-interaction-follow-up)

The launcher does not set `TERA_GAME_DATA_PATH`, so the server loaded the schema 31 cache in `data/game_data` from 2026-12-02. That cache has no skill stamina costs, so the Warrior roll cost 0 RE once the costs came only from the catalog. The server now refuses to start without a `catalog_manifest.json` of the current format, and the DataCenter fallback for missing items and skills was removed. The local `data/game_data` now holds the regenerated format 8 catalog, and the old cache is kept as `data/game_data.schema31-backup`. The generated catalog gives Warrior `20100` a 500 RE cost and declares `despawnAfterWork=false` for the root and the thorn bush, so the hardcoded fallback for those two objects was removed.

`ManaPoint` semantics: `TypeA` adds `effectValue` MP every `tickCycle` user heartbeats below maximum MP, in or out of combat. `TypeB` (Berserker) drains MP after the decay delay. The heartbeat length is still unknown, so MP regeneration still uses the old +4 % every 2 s rule. [Audit](GENERALIZATION.md#hardcoded-value-audit-2026-12-03)

Desktop checks: the yellow arrow over Tiaran's Root, using it and the delivery step, the RE bar dropping by 500 per roll, and rolls being rejected below 500 RE.

Rust formatting, Clippy and all 80 Rust tests passed. A release server started with the new catalog and refused the old cache with a clear error.

## Profiler, faster NPC tick and hardcoded value audit (2026-12-03)

`tera-profile` is a workspace crate for named-scope profiling. `tera_profile::scope!("a.b.c")` times a block, and `span` times a scope whose name is chosen at run time. The report nests scopes by name. `TERA_PROFILE_PATH` makes the server write a CSV and print the report on shutdown. The NPC tick, request routes and combat ticks are instrumented. [Profiling](PROFILING.md)

The profile showed perception at about 70 % of the NPC tick. Each NPC scanned every online player twice and checked visibility before distance. The tick now indexes players by zone once and scans once per NPC within the larger radius, with distance first, and iterates the NPC map directly. At 30,000 NPCs a tick takes 1.1–1.2 ms, down from 16–19 ms. At 9,600 NPCs with five players per space it takes 0.18 ms, down from about 4.3 ms. [Results](SIMULATION_RESEARCH.md#profile-and-optimization)

The hardcoded value audit compared the server's constants with the TW 100.02 `WorldData`, `UserData` and `NpcData` datasheets and the GF DataCenter. These values now come from `constants.tsv`: the client's next-level experience and level cap (previously `500 × L^2.2` and 70), the 15 s combat stance timeout, loot ownership of 45 s and despawn of 60 s with a 90-unit pickup range, HP regeneration of 0.5 % every 3 s, 30 % HP on revival and a 2,500-unit default NPC return distance. The open items are the class `ManaPoint` MP rules and NPC walk and run speeds, which GF strips. [Audit](GENERALIZATION.md#hardcoded-value-audit-2026-12-03)

Desktop checks: the experience bar after login and level-up, the 15 s stance exit, looting within 90 units, slower HP regeneration, 30 % HP after revival, and NPCs chasing up to 2,500 units from spawn.

Rust formatting, Clippy, the protocol progress check and all 80 Rust tests passed, and the benchmark is an additional ignored test.

## Class resources, ordered dispatch and the ECS benchmark (2026-12-03)

`tera_assets::class_resource` loads `combat/stamina.tsv`, including the per-level maximums. Every class with a `Stamina` entry now has a pool. Skill costs come only from the catalog's `Cost@st`. Regenerating pools such as Warrior RE (1,500, +150 per second) recover `recovery_normal × max` every `tick_ms`. Pools that skills generate (Gunner, Brawler, Ninja) start empty, and generation and decay are not implemented. Classes without a pool report `0/0` and reject skills with a stamina cost. Non-damaging evasive skills stay out of the combat stance for every class. The desktop client should show the Warrior RE bar as `1500/1500`.

Request dispatch now runs one loop over `Registry::routes`. `session/routes.rs` has one function per handler group, and a group can return `Outcome::Pass` so the next registered group answers. `Session` holds the account, visit, last character and encrypted writer. Next, move each route function into its owning module and have the progress report list them. [Generalization plan](GENERALIZATION.md#packet-dispatch)

The NPC storage benchmark found ECS-style parallel vectors no faster than the current structs. Grouping players by space was about 3× faster at 30,000 NPCs, and the production tick took four to six times as long as its perception work alone (16–17 ms at 30,000 NPCs). The next simulation work is a per-space player index and a profile of `NpcRegistry::tick`. An ECS is not planned. [Storage benchmark](SIMULATION_RESEARCH.md#npc-storage-layout-and-the-ecs-question)

Rust formatting, Clippy, the protocol progress check and all 78 Rust tests passed. The benchmark is an additional ignored test. Desktop verification of the RE bar and the rerouted requests is pending.

## C# retirement and curated gameplay tables (2026-12-03)

The repository is Rust-only. All 105 former C# request routes are registered in Rust: the achievement list, skill learn list, quest sharing and the empty native store catalog were the last ones, and appearance, guide, village-info and projectile-hit requests are explicitly ignored. The C# solution, tests, tools and benchmarks were removed, and CI runs only the Rust workspace and the protocol progress check. The encrypted combat-deadline benchmark client needs a Rust port.

`tera-codegen datasheets --input <Datasheet directory>` writes compact TSV tables to `assets/game`, and `tera-assets` embeds them. The damage engine, class HP and MP and level experience use them. A new character's HP and MP therefore follow the class tables, so desktop saves keep their stored values until the next level-up or recalculation. Regenerate the local catalog (format 8) so skills carry hit power. [Gameplay tables](../assets/game/README.md)

Rust formatting, workspace build, Clippy and all 77 Rust tests passed. Desktop verification of damage, HP and MP, experience and the ported routes is pending.

## Damage formula research, Rust progress and C# retirement start (2026-12-03)

The damage pipeline order is critical chance, basic power, critical power, combined physical and magical power, defence and post-damage adjustments. GF revision `387463` ships skill coefficients (`totalAtk`, `physicalFactor`, `magicalFactor`, `skillDamageType`, `ignoreDefence`), area attack coefficients and NPC `Stat` attack and defence. Base user stats and the world combat constants are stripped from GF `UserData` and `WorldData`; curated tables in `assets/game` supply them.

`cargo run -p tera-codegen -- progress` replaces the C# progress generator. It reports, per system, implemented opcodes against all GF `115.02` opcodes and the known fields in implemented packets. `Unk*` fields and `pad<N>` gaps count as unknown. Totals are 221 of 2,144 in-scope opcodes and 1,335 of 1,431 known fields, with eight anti-cheat and telemetry opcodes excluded. CI runs it with `--check`. [Progress by system](../README.md#progress-by-system)

Rust now handles `C_REQUEST_PLAYTIME`, `C_SIMPLE_TIP_REPEAT_CHECK`, `C_REQUEST_RIGHT_ITEM_LIST`, `C_EVENT_GUIDE` and `C_PLAYER_FLYING_LOCATION`. The C# `Tera.Portal` was removed because `tera-portal` serves the same endpoints. Remaining C#-only requests are the achievement list, skill learn list, quest sharing, native store product list and projectile hit reports, plus three no-op requests. The updated fidelity roadmap lists the retirement order and the generalization targets. Desktop verification of the new routes is pending. [Roadmap](../ROADMAP.md#rust-migration)

Rust formatting, workspace build, Clippy, all 72 Rust tests, the .NET build and all 71 .NET tests passed.

## Stepstone desktop report (2026-12-03)

The Castanic Warrior report identified missing Skirmish Running effects and unlimited Evasive Roll. Rust now starts the Skirmish Running self-buff at the authored targeting time, applies the speed bonus in combat, and spends the native 500 RE on Warrior rolls. The RE recovery rate is an emulator estimate. The encrypted fixture checks the buff, the cooldown packet's zero charge fields, two consecutive rolls, rejection with insufficient RE, and recovery.

Quest offers with localized text now open from the NPC menu. Needle and Thread starts a five-second recipe with its authored social animation. Work objects use ready, busy and inactive states, and non-despawning quest models remain visible in the current visit. The local world-content overlay supplies Niyum's eight waypoints and enables passive goat caution. GF contains the Niyum waypoint entries with no coordinates.

An encrypted run with the regenerated GF catalog verified the Skirmish Running packet, Evasive Roll cost and rejection, the five-second recipe, Niyum's patrol frame, goat caution, and Tiaran's Root remaining inactive after quest credit. A separate target query returned Varkas's authored 1,008 HP and the ordinary enemy flag. The generic damage formula can still kill Varkas on a critical hit. Desktop follow-up covers the `1000/1000` overlay, work-object arrows, NPC marker shapes, caution icon, and enemy HP panel. [Protocol evidence](PROTOCOL.md#stepstone-skill-and-interaction-follow-up)

Rust formatting, workspace build, Clippy, all 69 Rust tests, the .NET build, and all 71 .NET tests passed. Validation checked all 28 tables in the regenerated GF catalog.

## Generated protocol progress (2026-12-03)

The README and opcode registry are generated by `dotnet run --project tools/Tera.Codegen -- gen-progress`. The current Rust registry covers 91 of 105 C# request routes. The report lists the 14 missing routes, counts 121 Rust outgoing packet references and 213 shared layouts, and links to the gameplay evidence. GitHub Actions regenerates the report for the run summary and checks the committed files for stale output. [Progress by system](../README.md#progress-by-system)

## Rust combat stats, quest gates, and NPC patrols (2026-12-03)

Rust refreshes gear stats after equip, unequip, and enchant. Combat uses weapon attack, defense, and supported temporary Power and Endurance modifiers. Class passive movement speed is reflected in the HUD. Eligible glyphs can adjust cooldown and MP cost by skill category. The gear and glyph flow passed an encrypted fixture.

An encrypted session against the native GF catalog verified +60 run speed from the class passive, quest `59909` task 2 advancing once for an owned document, and patrol movement for NPC `599:124`. The catalog retains all authored quest prerequisites. NPC overlays can define ordered attacks and health thresholds.

The next gameplay work is to establish GF quest branch and timer transitions, map encounter phase actions, and verify exact damage, effect stacking, and movement in the desktop client. [Gameplay evidence](STATUS.md#rust-combat-stats-quest-gates-and-npc-behavior)

Rust formatting, workspace build, Clippy, all 68 Rust tests, the .NET build, and all 71 .NET tests passed. Catalog validation verified all 28 tables and reported 1,202 unresolved references.

## Independent NPC impact prototype (2026-12-03)

The opt-in `TERA_NPC_IMPACT_DEADLINES=1` path waits for the earliest pending impact within the existing NPC simulation task. It rechecks active action identity, world space, visibility, life and range. Perception, chase and action-end processing retain the existing cadence. The regression test checks duplicate, superseded and cross-instance entries. The encrypted fixture checks hit and action-end ordering.

At 32 private instances, three trials with a 350 ms authored fixture delay reduced the NPC impact overshoot p95 from 59.92–60.90 ms to 12.46–13.64 ms. With the 400 ms fixture it fell from 198.41–208.72 ms to 10.31–11.11 ms. The prototype remains opt-in. Repeat with denser encounters and GF desktop observations before selecting default scheduling or ownership. [NPC impact experiment](SIMULATION_RESEARCH.md#npc-impact-deadline-prototype)

Rust formatting, workspace build, Clippy, all 64 Rust tests, the .NET build and all 71 .NET tests passed.

## Combat deadline baseline for the architecture decision (2026-12-03)

The Release Rust server now supports an opt-in CSV trace through `TERA_TIMING_TRACE_PATH`. The encrypted benchmark uses a synthetic catalog and checks hits in isolated solo spaces. Three trials across each of 1, 8 and 32 instances verified 2,952 player hits in total. At 32 instances the p95 overshoot was 4.77–6.10 ms for player hits and 58.28–60.39 ms for NPC hits with a 350 ms authored fixture delay. Changing only that delay to 400 ms raised the NPC p95 to 198.48–204.17 ms across three more trials. The p95 from per-attack dispatch to NPC hit application was at most 1 µs. Compare a deadline-driven NPC impact prototype against the existing tick-based impact dispatch using this fixture. [Combat timing and reproduction](SIMULATION_RESEARCH.md#combat-deadlines-and-private-instances)

Rust formatting, workspace build, Clippy, all 63 Rust tests, the .NET build and all 71 .NET tests passed. The fixture uses one NPC per instance. Dense combat, large concurrent workloads and GF desktop observations remain separate checkpoints before selecting a backend.

## Simulation architecture evidence (2026-12-03)

The verified GF client inventory now covers cooked package, script and movie families. Fresh decompilation of the Party Window ticker and cooldown widget matches the retained output. The UI requests a 200 ms observer interval, which is specific to display updates. The public research notes describe the current Rust ownership, scheduling paths and the evidence required before choosing a backend. [Simulation research](SIMULATION_RESEARCH.md)

Three Release encrypted loopback trials per scenario collected 120 samples each. Idle ping p95 was 164–169 µs, movement followed by ping was 253–285 µs, and movement received by a second local client was 188–218 µs. The archived static evidence and probe sources remain local. Next measure scheduled and actual dispatch in production combat and independent instances, and capture GF desktop playback separately. The architecture decision is open. [Timing fixtures](SIMULATION_RESEARCH.md#timing-fixtures-for-the-architecture-decision)

## Gameplay Fidelity v3 DataCenter formats, incremental builds and source audit (2026-12-03)

The CLI exports full or selective lossless XML, loads versioned MessagePack catalogs, projects independent tables with a bounded worker pool and reuses verified results. An unchanged source reuses the whole catalog. With changed input, the JSON tables are reprojected and the packer reuses unchanged binary tables by checksum. The synthetic pipeline changed an item level and verified 26 of 28 tables were reused while the runtime loaded the new value. [CLI architecture](ARCHITECTURE.md#runtime-catalog-generation)

On GF revision `387463`, full XML emitted 15,969,023 element occurrences and 58,154,661 attributes. One- and four-worker projections and a reused JSON build matched byte for byte. Local Release timings were 4.73 s with one worker, 3.28 s with four workers and 0.48 s for full reuse. The binary catalog occupied 88.5 MB versus 174.3 MB for JSON and TSV. Both encodings produced the same audit and verified all 28 checksums.

Unique authored work-task references resolved 19 missing catalog references. An encrypted client used work object `61` in zone `7023` and progressed from `60102:1` to task 2 with the packed catalog. The Velika checkpoint for `59911:6` also passed on that catalog. Of 1,202 unresolved references, the checked raw sheets lack 1,175 target keys and contain 27 targets excluded by the current projection. The report retains 14 skill grants outside the supported player-template range and 13 unowned work-object references with shared objectives or a conflicting task window. [Protocol evidence](PROTOCOL.md#gameplay-fidelity-evidence)

Authored impact areas supply scalar reach for 411 NPC attacks with no usable `attackRange`. Nine attacks still use the fixed range fallback and 4,210 use the first-hit delay fallback. The runtime can report both when exercised. The attribute inventory reports unclassified type codes in 573 sheets, with all such occurrences resolving to a string candidate on GF `387463`. Continue source or behavioral research for unresolved records and the Stepstone movie and Pegasus travel. [Status](STATUS.md#rust-datacenter-extraction)

Rust formatting, workspace build, Clippy, all 63 Rust tests, the .NET build and all 71 .NET tests passed. Selective GF XML and JSON had identical sheet digests, and catalogs built from the full XML and JSON extractions matched across all 29 files.

## Gameplay Fidelity v3 Velika item delivery (2026-12-03)

The GF importer now makes untimed item deliveries playable when the source provides a recipient, item IDs and quantities. A final delivery consumes its required items and grants the selected quest payout in the same SQLite transaction. The encrypted loopback probe started from `59911:6` in Velika with one of its two required items. NPC `63:1107` preserved that item and the active task on the first attempt. With both items present, a fresh dialog completed the quest, consumed both items and persisted both riding books and the Velika scroll. Replaying a closed dialog granted no additional items. [Protocol evidence](PROTOCOL.md#gameplay-fidelity-evidence)

The headless checkpoint verifies the turn-in. The continuous Stepstone route still needs the task 3 movie and native Pegasus travel. Continue with the remaining event evidence for `59911`. [Gameplay fidelity roadmap](../ROADMAP.md#phase-6--gameplay-fidelity)

Regeneration projected 277 additional delivery tasks and changed only the quest table, unsupported-task report and manifest. Catalog validation verified all 28 manifest checksums. Rust formatting, workspace build, Clippy, all 61 Rust tests, the .NET build and all 71 .NET tests passed.

## Gameplay Fidelity v3 Velika movement and channeling zones (2026-12-03)

GF `ContinentData.inChannelingContinent` resolves nine tracker conflicts to a unique destination world. Four have supported terrain-relative fences and five remain blocked by absolute fence heights. The Velika arrival for `59911:5` resolves separately. Its authored target contains a Pegasus map marker in zone `7005` and the following delivery points to the same hunting zone. The merged catalog projects 390 of 443 movement tasks, with 41 remaining tracker conflicts, five missing territories, five absolute-height fences and two timed tasks. [Movement projection](ARCHITECTURE.md#runtime-catalog-generation)

Encrypted probes confirmed that the same coordinates leave `59911` at task 5 in zone `5` and advance it to task 6 on polygon entry in zone `7005`. The zone `7005` probe also checked outside and above the fence. An independent native-catalog run advanced `17202` from task 2 to 3 through the channeling relation. The probes started from disposable saves. Native Pegasus travel and delivery of the two items in `59911:6` remain separate parts of the Velika quest path. [Protocol evidence](PROTOCOL.md#gameplay-fidelity-evidence)

The five missing territory IDs are absent from all GF `TerritoryData` sheets. Regeneration changed only five quest tasks and their coverage and integrity metadata. Formatting, Rust workspace build, Clippy, all 60 Rust tests, the .NET build and all 71 .NET tests passed.

## Gameplay Fidelity v3 native movement territories (2026-12-03)

The GF `387463` catalog now projects 385 of 443 movement tasks by resolving the quest target pair through `TerritoryData` and `ContinentData`. The unresolved report records 51 tracker-zone conflicts, five missing territory records and two timed objectives. The existing `59904` area is preserved. The projected height uses the previous tutorial allowance of 230 units below the fence and 200 above it. [Resolution rules](ARCHITECTURE.md#runtime-catalog-generation)

Encrypted loopback runs using the native catalog advanced `59906` task 1 and `59910` task 3 on entry, persisted the new steps and preserved the original steps while outside the polygon or above its allowed height. The next evidence pass should check whether the conflicting tracker headers represent world-zone aliases or display hints. Quest `59911` task 5 is a concrete case on the route to Velika. Desktop verification remains on the roadmap. [Protocol evidence](PROTOCOL.md#gameplay-fidelity-evidence)

Regeneration changed only the quest table, unsupported-task report and manifest. Rust formatting, workspace build, Clippy, all 60 Rust tests, the .NET build and all 71 .NET tests passed.

## Gameplay Fidelity v3 field coverage for quest events and combat (2026-12-03)

Format 2 of `world_field_coverage.json` adds movement, movie and teleport task fields plus aggregate player skill and NPC attack coverage. GF revision `387463` has 443 movement tasks with authored territory IDs and one native movement projection, 89 movie tasks without an authored movie ID, and 67 teleport tasks without an authored destination or heading. The report counts 4,210 fallback NPC first-hit delays, 420 fallback NPC ranges and 165 projected player projectiles whose range and radius are estimated. Independent scans matched the quest event, NPC first-hit fallback and projectile counts. Two Release reports were byte-identical, and regeneration reproduced all 29 catalog files byte for byte. Formatting, Rust workspace build, Clippy, all 59 Rust tests, the .NET build and all 71 .NET tests passed.

The field report includes the subsequent movement resolution decisions. [Field coverage format](ARCHITECTURE.md#catalog-validation)

## Gameplay Fidelity v3 field coverage for world content (2026-12-03)

The Rust `coverage` command now writes `world_field_coverage.json`. It counts raw source availability separately from catalog population and includes field statuses by work-object and teleport IDs. The GF `387463` scan confirmed that the phase fields are absent from all 25,979 NPC template rows, coordinates and headings are absent from all 1,078 eligible teleport rows, and work effect groups are absent from all 168 quest-owned work-object rows. A separate raw extraction scan produced the same counts. [Field coverage format](ARCHITECTURE.md#catalog-validation)

Two Release runs produced byte-identical reports in 1.23 s and 1.19 s. The synthetic CLI fixture verifies a valid zero heading, an invalid position, an omitted heading, and a duplicate source row whose fields do not replace the first entry. Rust formatting, workspace build, Clippy, all 59 Rust tests, the .NET build and all 71 .NET tests passed. Continue with field coverage for quest event payloads, player skills and NPC attacks. Desktop playback and Abnormality stat modifiers remain separate fidelity work.

## Gameplay Fidelity v3 weighted work effects (2026-12-03)

Rust now executes imported weighted work outcomes after authoritative objective credit. It reuses living NPCs from the same work-object placement and scopes NPC and area effects to the current world instance. Area effects use catalog durations and expire through the existing abnormality lifecycle. Work credit honors the objective's configured count. Quest teleports wait for the persisted task transition. Encrypted tests cover repeated interactions, radius checks, solo isolation and unassigned probability. Disposable GF catalog runs observed the NPC from work object `5` and both configured alternatives from work object `50616`. [Protocol evidence](PROTOCOL.md#npc-phases-and-work-object-effects)

Formatting, workspace build, Clippy, all 59 Rust tests, the .NET build and all 71 .NET tests passed. Terrain placement and abnormality stat modifiers remain separate fidelity work. Continue with field-level interpretation reporting or the pending desktop regression pass.

## Gameplay Fidelity v3 native world-content import (2026-12-03)

The Rust DataCenter CLI can generate a world-content overlay directly from local XML and a normalized catalog. On the GF `387463` catalog, all seven output sections and import decisions matched the .NET baseline. Both added 809 NPC phases, 6,959 perception profiles and 30 work effects. Two Rust runs produced byte-identical output. The disposable Rust server loaded the generated overlay and passed the encrypted doll checkpoint. [Verified results](STATUS.md#rust-datacenter-extraction)

Formatting, Rust workspace build, Clippy, all 56 Rust tests, the .NET build and all 71 .NET tests passed. Continue with the field-level interpretation report or the weighted work effects. The Stepstone desktop playback check remains open.

## Gameplay Fidelity v3 Stepstone loopback timing (2026-12-03)

Set `TERA_TRACE_WORK_TRAVEL=1` before starting the GPUI launcher or the Rust server to log the interval between the two completed socket writes. Three encrypted runs on GF catalog revision `387463` measured 8–10 µs between the server writes and 10–14 µs between the client reads for the doll's script `5990001` and the load of zone `9827`. Each run started from saved task 9 with a disposable database, persisted task 10 and spawned in the destination with the retained heading. Rust and .NET builds and all 55 Rust and 71 .NET tests passed. Rust formatting and Clippy passed as well.

The next checkpoint is the GF desktop client at quest `59902`, task 9. Record whether the departure effect is visible before the topology changes and compare it with the `[WorkTravel]` entry in `data/rust_server.log`. [Protocol evidence](PROTOCOL.md#stepstone-world-content-source-audit)

## Gameplay Fidelity v3 Stepstone departure timing follow-up (2026-12-03)

The verified GF client defines the three configured departure scripts with 5,000, 3,000 and 4,200 ms presentation timelines. Rust currently emits the departure script and the topology load in the same response sequence. Capture their arrival times and the client presentation during a desktop Stepstone pass before deciding how to schedule travel. The local source comparison is recorded in ignored research notes. [Protocol evidence](PROTOCOL.md#stepstone-world-content-source-audit)

## Gameplay Fidelity v3 Stepstone world-content source audit (2026-12-03)

The installed DataCenter hash matched the verified GF `115.02` file. Selective extracts of revision `387463` confirmed the three configured work-object windows and teleport zones. The work records lack `WorkGroup` effects. The teleport rows lack positions and headings. Quest `59902` task 10 matches the configured arrival coordinates exactly. Quest `59910` task 3 supplies a different tracker position. The client also holds the relevant presentation scripts and the Shadetree movie group, while the inspected task and work bodies omit their server-side assignments. [Field-level evidence](PROTOCOL.md#stepstone-world-content-source-audit)

The client contains all 24 configured phase templates and all five perception templates. The audited template rows lack phase fields and the five perception records have empty `Aggro` nodes. Keep the existing rules until authorized version-matched data or a desktop trace establishes the missing values. Use the existing encrypted Stepstone checkpoint to compare server packets and persisted quest state when checking additional evidence. The optional importer port remains on the roadmap.

## Gameplay Fidelity v3 runtime fallback reporting and benchmark (2026-12-03)

The Rust server writes `data/fallback_usage.json` by default. It records player skill, NPC attack and quest travel defaults with the relevant catalog IDs. Encrypted tests cover aggregation, NPC timing and deduplication of blocked quest teleports. The isolated GF Stepstone checkpoint persisted task 10 of quest `59902` and entered zone `9827` with the previous heading. Its report recorded the retained heading for work object `81813` and estimated damage for NPC `827:5017` using attack `1106`. Desktop verification remains separate. [Verification details](STATUS.md#rust-port-verification)

The benchmark example completed two Release samples against GF revision `387463`. The median was 0.434 s for unpacking and parsing, 51.1 s for full export, 5.43 s for catalog generation and hashing, and 0.428 s for runtime loading. Regeneration after the work-object ID change reproduced all 29 catalog files and the reference audit byte for byte. All 55 Rust tests and 71 .NET tests passed. Rust formatting, builds and Clippy with warnings denied passed, and the .NET solution built without warnings.

Use the fallback report when investigating field-level interpretation. [Gameplay Fidelity v3](../ROADMAP.md#gameplay-fidelity-v3)

## Gameplay Fidelity v3: coverage reporting, sheet diff and CI (2026-12-02)

`tera-datacenter coverage` reports raw extraction, quest interpretation, unidentified raw type candidates and unresolved player skill references. GF revision `387463` produced 4,272 supported task projections, 2,822 unsupported tasks and 222 unresolved player skill references. `diff` compares the ordered content of named sheets across full or selective extractions. GF self-comparison verified 651 sheet names in 11.0 seconds. A full versus selective comparison verified both item sheets in 4.5 seconds. The source available for these runs was revision `387463`. [Validation details](ARCHITECTURE.md#catalog-validation)

Windows CI now has a DataCenter test step with an encrypted synthetic fixture for two revisions. The test goes through extraction, generation, validation, audit, coverage and diff. All 53 Rust tests and 71 .NET tests passed locally. Formatting, Rust workspace build, Clippy with warnings denied and the .NET build passed.

See [Gameplay Fidelity v3](../ROADMAP.md#gameplay-fidelity-v3) for the remaining milestones.

## Gameplay Fidelity v3: catalog validation and reference audit (2026-12-02)

`tera-datacenter validate --catalog <directory>` validates the manifest, all 28 data files and catalog structure. Format 7 records SHA-256 and sizes for all data files and fingerprints the unpacked DataCenter source. `audit --input <full-extraction> --catalog <directory>` checks the source and lists unresolved references. Format 6 retains structural validation. The GF revision `387463` catalog verified all checksums and reported 1,186 unresolved references. [Validation details](ARCHITECTURE.md#catalog-validation)

Independent hashing and repeated runs verified the manifest and deterministic audit. The CLI rejected a same-size edit, an incorrect source hash and a mismatched task total. All 52 Rust tests and 71 .NET tests passed. Rust formatting, workspace build, Clippy with warnings denied and the .NET build passed.

See [Gameplay Fidelity v3](../ROADMAP.md#gameplay-fidelity-v3) for the remaining milestones.

## Gameplay Fidelity v3: native world and service tables (2026-12-02)

The Rust catalog now generates the remaining 13 tables for item use, villager dialogues and services, achievements, Pegasus, abnormalities, crests and passivities, crafting, enchanting, inventory expansion and skill polishing. All 13 match the local GF revision `387463` schema 31 cache. The Rust exporter covers all 26 active C# data tables and writes a total of 29 files. Two runs produced byte-identical output. [Verification counts](STATUS.md#rust-datacenter-extraction)

The Rust build, formatting, Clippy with warnings denied and all 51 Rust tests passed. The .NET solution built without warnings and all 71 tests passed. A disposable headless Rust server used the generated directory directly and served status and the full shop catalog with the client image absent. Gameplay integration of the new service projections remains separate. The optional world-content overlay importer still uses C# tooling.

See [Gameplay Fidelity v3](../ROADMAP.md#gameplay-fidelity-v3) for the remaining milestones.

## Gameplay Fidelity v3: native equipment and shop catalog (2026-12-02)

The Rust catalog now generates `equipment_stats.json` and `shop_items.json`. GF revision `387463` matches the local schema 31 cache for all 94,724 equipment records and 1,337 product records, including prices, quantities, tooltip text and product order. Existing native item metadata matched the previous Rust catalog. Repeating generation produced byte-identical output. A disposable headless Rust server used the generated directory directly and served the complete shop list, category and ID filters, and shop HTML. [Verification counts](STATUS.md#rust-datacenter-extraction)

Rust formatting, workspace build, Clippy with warnings denied and all 51 Rust tests passed. The .NET solution built without warnings and all 71 tests passed. A synthetic tooltip regression covers case-insensitive control tokens and UTF-16 truncation.

See [Gameplay Fidelity v3](../ROADMAP.md#gameplay-fidelity-v3) for the remaining milestones.

## Gameplay Fidelity v3: native quest and work-object catalog (2026-12-02)

The Rust catalog now generates `quests.json`, `work_objects.json`, `quest_collections.json`, `teleports.json` and `unsupported_quests.json`. GF revision `387463` matches the local schema 31 cache for all four gameplay tables after normalizing omitted defaults. The separate report inventories 2,822 unsupported tasks by quest ID, task ID and source task name. Repeating generation produced byte-identical output. [Verification counts](STATUS.md#rust-datacenter-extraction)

The Rust build, formatting, Clippy with warnings denied and all 50 Rust tests passed. The .NET solution built without warnings and all 71 tests passed. A disposable headless Rust server used the generated catalog directory directly and answered HTTP 200 on `/api/status`. An encrypted client accepted the opening journal snapshot, contacted the guide and completed work object `81809`. SQLite retained quest `59901` at task 3. [Protocol evidence](PROTOCOL.md#gameplay-fidelity-evidence)

See [Gameplay Fidelity v3](../ROADMAP.md#gameplay-fidelity-v3) for the remaining milestones.

## Gameplay Fidelity v3: native NPC templates and spawns (2026-12-02)

The Rust catalog now generates `npcs.tsv`, `spawns.tsv` and `ambient_npcs.json`. Verified revision `387463` matches the local schema 31 cache for 25,979 NPC templates, 42,002 standard spawns and 494 ambient placements. The ambient comparison includes headings and binary32 patrol coordinates. The manifest found zero standard spawns without a matching template. [Verification counts](STATUS.md#rust-datacenter-extraction)

Rust formatting, workspace build, Clippy with warnings denied and all 49 Rust tests passed. The .NET solution built without warnings and all 71 tests passed. A disposable headless Rust server loaded the nine generated files with the remaining schema 31 tables and returned HTTP 200 on `/api/status` with the client image absent. Desktop verification remains open.

See [Gameplay Fidelity v3](../ROADMAP.md#gameplay-fidelity-v3) for the remaining milestones.

## Gameplay Fidelity v3: native player and NPC skill catalog (2026-12-02)

The Rust catalog now generates `player_skills.json`, `npc_skills.json` and `skills.tsv`. Local GF revision `387463` matches the schema 31 cache field by field for the 46,660 player definitions and the 35,193 previously cached NPC attacks. The Rust output preserves 34,989 additional eligible NPC attacks after removing the eight-entry cap. A synthetic regression checks order, deduplication and retention of a ninth attack. Runtime support for additional attack selection, impact geometry and projectiles remains a separate milestone. [Verification counts](STATUS.md#rust-datacenter-extraction)

Rust formatting, workspace build, Clippy with warnings denied and all 48 Rust tests passed. The .NET solution built without warnings and all 71 tests passed. A disposable headless Rust server loaded the six generated files with the remaining schema 31 tables and returned HTTP 200 on `/api/status` with the client image absent. Desktop verification remains open.

See [Gameplay Fidelity v3](../ROADMAP.md#gameplay-fidelity-v3) for the remaining milestones.

## Gameplay Fidelity v3: native item and class skill catalog (2026-12-02)

`tera-datacenter catalog --input <full-extraction> --output <new-directory>` produces runtime item levels, categories, cooldowns and class skill grants. It reads the full extraction's unpacked image, validates the size and revision, and records the output counts in a versioned manifest. The Rust server can load the new tables through the existing catalog path. GF revision `387463` matches the local schema 31 cache for every legacy level, cooldown, category and class grant. It supplies categories for another 42,466 items. Repeated generation produced byte-identical files. [Verification counts](STATUS.md#rust-datacenter-extraction)

See [Gameplay Fidelity v3](../ROADMAP.md#gameplay-fidelity-v3) for the remaining milestones.

Rust formatting, workspace build, Clippy with warnings denied and all 47 tests passed. The .NET build and all 71 tests passed. An encrypted inventory test exercised the native item metadata loader. A disposable headless server loaded the generated tables alongside the remaining schema 31 tables and returned HTTP 200 on `/api/status` with the original item JSON files and client image absent.

## Gameplay Fidelity v3: native DataCenter export (2026-12-02)

The Rust CLI now supports `inspect --input` and full or selective `extract`. The export retains source-order occurrences, original attribute and element words, exact float bits and invalid UTF-16 code units. A full export includes the unpacked image. The report inventories source structure and flags unclassified type codes separately from interpreted gameplay data. Cached template skill grants retain all IDs, including entries after the former 24-skill cap. See [DataCenter extraction](ARCHITECTURE.md#datacenter-extraction).

The installed GF DataCenter matched the documented SHA-256. The optimized full export completed in about 53 seconds and wrote about 9.83 GB across four files. The image revision and the per-sheet totals agree with the summary. Two selective exports of `ItemData` and `EquipmentData` produced byte-identical JSON and reports with the sheet arguments reversed. The Rust workspace build, formatting, Clippy with warnings denied and all 47 tests passed. The .NET solution built without warnings and all 71 tests passed.

See [Gameplay Fidelity v3](../ROADMAP.md#gameplay-fidelity-v3) for the remaining milestones.

## Argon Predator visibility after relog

The local Rust log records repeated 115 HP hits from Argon Predator (`828:5000`) in the Shadetree encounter. That run does not include matching spawn diagnostics, so it establishes the damage source without establishing what the client rendered. Source review found that NPC visibility was shared with the simulation before the session wrote its spawn frames. The session now publishes new visibility after the writes and withdraws hidden NPCs before sending despawns. The new `[NpcSpawn] Sent` diagnostic associates the game ID with the receiving character. Recheck a desktop relog during quest `59906`, task 5, and compare the spawn and hit lines for the same game ID.

## Rust server directory refactor

Implemented the quest, HTTP and session module layout, shared blocking database access, catalog-independent starter seeding and launcher changelog extraction. The existing encrypted two-client test delivered a whisper between the halves of a frame header and decoded the next request. Onboarding passed with zero and twelve NPC templates. A disposable headless instance served all five HTTP routes. See the [architecture](ARCHITECTURE.md#server-module-layout). Desktop client validation remains pending.

## Rust directory and dependency review (2026-12-02)

The [architecture review](ARCHITECTURE.md#server-module-layout) proposes incremental quest, HTTP and session directories. Start with the four copies of quest task item conversion. The review also identifies shared SQLite access owned by the lobby module, a starter-equipment heuristic and launcher changelog ownership. This investigation updated documentation only.

## Rust modularity implementation (2026-12-02)

Gameplay and HTTP now share online player state through `server::online`. HTTP snapshots copy only the six public player fields. Combat and quest rewards share `server::progression`. The database parcel module owns mailbox persistence and uses one row decoder for list and detail queries. Launcher state owns polling and processes, while GPUI components, tabs and panels live under `launcher/src/views`.

All 40 Rust tests and 71 .NET tests passed. Rust formatting, workspace build, Clippy with warnings denied and the .NET build passed. The Rust build used a separate output directory because the running server and launcher held the default executables open. Desktop verification of tab switching, pagination and session controls is pending.

## Rust new-character onboarding fixes: lobby starter gear, full initial vitals, and opening quest 59901 (2026-12-02)

Fixed four Rust onboarding regressions surfaced during live desktop testing on GF `115.02`:
- **Starter equipment on character creation & Character Select (`S_GET_USER_LIST`)**: Added idempotent `Store::ensure_starter_equipment` and `Store::ensure_starter_items` in `crates/database/src/inventory.rs` (backed by `equipment_seeded` / `inventory_seeded`). `lobby::dispatch` now seeds starter gear & potions immediately on `C_CREATE_USER` (when `catalog.npc_template_count() > 10`) and backfills unseeded characters on `C_GET_USER_LIST` and `Visit::select` so starter gear appears right away in Character Select and in-game.
- **100% initial HP/MP & logout vitals persistence**: Added `tera_database::class_max_vitals` and updated `Store::create_with_id` to explicitly store 100% class-specific level-1 HP/MP instead of relying on SQLite column defaults (which were `500`/`500` on older local DBs). Updated `Visit::drop` to persist current `hp`/`mp` alongside location via `Store::save_world_state`.
- **Opening storyline quest `#59901` & intro movie `3001`**: Updated `journal::initial` in `crates/server/src/journal.rs` to auto-accept quest `59901` (first `VisitNpc` task) and emit `S_PLAY_MOVIE { Movie: 3001 }` for fresh characters entering zone `5`.
- **Timed multi-stage skill animations & redirected cooldowns**: Replaced synchronous 0 ms `S_ACTION_END` in `crates/server/src/combat.rs` with timed stage advancement (`CombatState::deadline` + `combat::tick` in `crates/server/src/main.rs`), added `AnimSeq` (`StageAnimSeqs`) + combo-cancel `Type: 4`, fixed held/charged `C_PRESS_SKILL` (`HitOnRelease` + 8 s hold window), added 5-second out-of-combat stance reset (`S_USER_STATUS { Status: 0 }`), and added `RedirectSkillId` / `CombatCatalog::skill_cooldown` in `crates/datacenter/src/combat.rs`.
- **Ambient critters, world NPC dialogs/markers/AOI, and logout UI settings**: Loaded `ambient_npcs.json` in `crates/datacenter/src/combat.rs` (marked passive so ambient critters don't retaliate), bridged `WorldNpcs` into `Dialogs` (`ActorSource::WorldNpc` + `dialog::sync_world_npcs`) with per-NPC quest markers and movement AOI spawning, and preserved `last_character_id` / non-early-return `C_EXIT` in `crates/server/src/main.rs` so trailing `C_SAVE_CLIENT_USER_SETTING` UI layouts persist on logout/exit.
- **Quest collections (Sticky Grass `#402`), `world_content.json` NPC phasing, and target HP bars**: Loaded `quest_collections.json` in `crates/datacenter/src/cache.rs` and wired `gathering::sync_quest_collections` + `Kind == 5` Gather quest objective credit in `crates/server/src/gathering.rs`; loaded `config/world_content.json` + `data/world_content.local.json` (`npcPhases` & `npcPlacements`) plus `npcs.tsv` phase columns and filtered/despawned phased NPCs (`is_npc_visible` — fixing duplicate Anya variants and premature Torn Zo-Zo); added `S_NPC_STATUS` + `S_SHOW_HP` on every combat hit in `crates/server/src/combat.rs`.
- **Quest `UseItem` (Needle and Thread), stale marker cleanup, and combat hit timing/HP bars**: Added `UseItem` (`Kind == 6`) and `DeliverItem` (`Kind == 7`) handling in `crates/server/src/consumables.rs` (advancing quest `59902` task 7 -> 8, consuming Sticky Grass + Torn Zo-Zo, granting Patched Zo-Zo, and swapping phased Anya `599:122` -> `599:116`), updated `dialog::reconcile_markers` to refresh `S_CLEAR_WORLD_QUEST_VILLAGER_INFO` / `S_WORLD_QUEST_VILLAGER_INFO` and synced markers after `work_objects::tick`, fixed `S_SHOW_HP.Enemy = !is_villager` (red bar for critters/mobs), aligned damage scaling & crits with C# `Progression.cs`, and added delayed impact resolution (`PendingHit` via `Impacts` / `HitDelayMs`) in `crates/server/src/combat.rs`.
- **Repaired Zo-Zo doll (`599:202` -> `81813` -> Shadetree `9827`) & charge-skill release chaining**: Deduplicated `world_content.json` `npcPlacements` against existing spawns (eliminating duplicate Zo-Zo dolls), loaded `workVisuals` / `workEffects` / `teleports` onto `RuntimeCatalog::work_objects`, routed `C_NPC_CONTACT` on visual NPCs (`599:202`) to `work_objects::prepare_visual_npc` (`81813` + departure script `5990001` + teleport `5990200` to zone `9827`), and chained charge-skill releases (`C_PRESS_SKILL(Press=false)` on `HitOnRelease` skills like Berserker Thunder Strike `30100`) into their `+10` (+ overcharge tier `0..=3`) release swing skill (`30110..30113`).
- **NPC retaliation skill crash fix (`npc_skills.json`)**: Loaded `data/game_data/npc_skills.json` into `CombatCatalog::npc_attack_skills` (`crates/datacenter/src/combat.rs`) and replaced the hardcoded `1101` NPC retaliation skill ID in `crates/server/src/npcs.rs` with each NPC's real `SkillData` attack skill (e.g. `1106` for `827:5017` Ghilliedhu, `2101` for `827:5019` Varkas), preventing `TERA.exe` crashes when Shadetree mobs retaliate.
- **NPC perception (`npcPerceptions`), Axe Block zero-damage, and single-hit melee deduplication**: Loaded `npcPerceptions` from `world_content.json` / `world_content.local.json` into `NpcBehaviorRule` (`alert_radius`, `alert_angle`, `view_angle`, `aggressive`, `aggro_radius`), added alert turning (`S_NPC_LOCATION` + `S_NPC_STATUS`) and aggro marking (`S_NPC_TARGET_USER`) in `crates/server/src/npcs.rs`, ensured `C_PRESS_SKILL` held presses (e.g. Axe Block `20100`) never deal damage on press, skipped `t = 0` targeting entries when delayed swing impacts exist, and deduplicated `hit_targets` per `ActiveSkill` so overlapping melee sweep volumes hit each target once per swing.
- **Equipment drag slot resolution, Tiaran Sapling phasing, and Shadetree instance quest `59906`**: Fixed `C_MOVE_ITEM` into `Container::Equipment` with `ToSlot == 0` in `crates/server/src/inventory.rs` to resolve the real equipment slot from item category (preventing weapons from landing in invisible slot `0` and preserving swap + item-level recalculation); phased `827:233` and `827:236` in `config/world_content.json` to eliminate duplicate Tiaran Sapling nameplates; loaded `instanceQuests` (`59906` `startArea`, `stages`, `movieId`, `destination`) in `RuntimeCatalog::load_world_content` and completed final-step teleporting work-object quests (such as `59905`) in `crates/server/src/work_objects.rs` so `59906` starts immediately on arrival in zone `9828`.
- **Timed NPC attack animations & delayed dodgeable impacts**: Added `ActiveNpcAttack` in `crates/server/src/npcs.rs` so hostile NPCs broadcast `S_ACTION_STAGE` with `Speed: 1.0`, `ProjectileSpeed: 1.0`, and `EffectScale: 1.0`, delay damage until `hit_delay_ms` (checking range at impact time and setting `DamageType: 1`), and delay `S_ACTION_END` until `duration_ms` instead of cancelling animations on the same tick.
- **Shadetree `9828` encounter phasing, `S_QUEST_INFO.Dialogs` markers, and kill-to-movie progression**: Added `npcPhases` for `828:5006` (Argon Sentry), `828:5011` (Argon Striker), and `828:5000` (Argon Predator) in `config/world_content.json` and cleared aggro/attacks on phased despawn in `crates/server/src/npcs.rs`; populated `QuestInfoEntry.Dialogs` in `crates/server/src/quests/journal.rs` (filtering completed kill objectives via `JournalTask::incomplete_target_npcs` so stale monster markers disappear and radar/minimap points directly to Argon Predator `828:5000`); and triggered `work_objects::sync` after kill-quest transitions in `crates/server/src/combat.rs` so task `5 -> 6` immediately plays movie `3002` and teleports back to zone `5`.
- **Visibility-gated combat & AI (`online::Player::visible_npcs`) + client-range AOI (`1800`/`2200`)**: Mirrored each session's `visit.visible_npcs` onto `online::Player::visible_npcs` (`crates/server/src/online.rs`, `world.rs`, `dialog.rs`) and enforced `visible_npcs.contains(&npc.game_id)` in `NpcRegistry::find_targets` (`crates/server/src/combat.rs`) and `NpcRegistry::tick` (respawn, aggro/alert perception, active attack hits, and chase/leash in `crates/server/src/npcs.rs`); tightened `AOI_RADIUS_SQ` from `5500` to `1800` (with `2200` despawn hysteresis) so distant aggressive bosses like Argon Predator (`828:5000` at `2026` units from login) are not spawned outside client draw distance and then chased invisibly, plus added `[Combat]` hit diagnostics.
- **Verification**: `cargo fmt --all -- --check`, `cargo test --workspace --locked` (**45 Rust tests**), and `cargo clippy --workspace --all-targets -- -D warnings` all passed with zero warnings.

## Rust modularity review (2026-12-02)

Static inspection identified four independent refactoring candidates, in suggested order:

1. Move the online player types, lookup, game ID and space comparison out of `server/src/status.rs` into a server module shared by HTTP and gameplay. World, parties, peers and NPC simulation already depend on those definitions. Preserve the status JSON fields and coordinate rounding.
2. Move `calculate_progression` out of `server/src/dialog.rs`. Both combat and quest rewards call it. Cover level thresholds and multi-level rewards before extracting further quest logic.
3. Group parcel persistence in a database module. `list_parcels` and `get_parcel` duplicate the same nine-column row mapping. Keep balance, inventory and claim updates inside the same immediate transaction. Verify rollback with a full inventory and ensure a second claim cannot grant another reward.
4. Extract GPUI components and tab views from `launcher/src/main.rs`. Start with the shared button and field constructors, then split the 440-line news tab by panel. Keep polling and process ownership with the launcher state. Verify tab switching, pagination and session controls on the desktop.

Paths above are relative to `crates/`. This review changed documentation only. Live client verification remains pending.

## Rust migration completion: services, local /shop + GM bridge, GPUI launcher parity, and DataCenter CLI patcher (2026-12-02)

Completed the remaining Rust migration items across server, database, GPUI launcher, and DataCenter CLI:
- **Glyphs/Crests, Native Mail/Parcel & Unstuck**: Added `character_parcels` to SQLite (`crates/database/schema.sql`), transactional crest & parcel persistence in `crates/database/src/services.rs`, and `crates/server/src/services.rs` routing `C_CREST_APPLY`, `C_CREST_APPLY_LIST`, `C_CREST_DISAPPLY_ALL`, `C_LIST_PARCEL`, `C_SHOW_PARCEL_MESSAGE`, `C_RECV_PARCEL`, `C_DELETE_PARCEL`, `C_SHOW_AWESOMIUMWEB_SHOP`, `C_REQUEST_COUPON_LIST`, and `C_TELEPORT_TO_VILLAGE`.
- **Local `/shop` HTTP UI & GM Bridge**: Loaded `shop_items.json` into `RuntimeCatalog` and extended `crates/server/src/status.rs` with `GET /shop`, `GET /api/shop/catalog`, `POST /api/shop/buy` (live inventory delivery + system chat), and `POST /api/gm/command` (`!item`, `!gold`, `!mail`, `!announce`).
- **GPUI Launcher Parity (`crates/launcher`)**: Rebuilt `crates/launcher` 1:1 with the DarkBlood / Avalonia `MainWindow.axaml` layout in the TERA Arborea Cyan (`#0EA5E9`) & Gold (`#E2B765`) dark theme (`1060x680`, header emblem + 3 tabs `NEWS & SERVER` / `GM CONSOLE` / `IPC & LOGS` + status pill, paginated `RELEASE CHANGELOG`, `SERVER CONNECTION` + `Test Server` TCP/HTTP probe + `Start/Stop Local Server`, `MULTIBOX & SESSIONS` 1–4 clients, GM Console chips + output log, IPC/server log viewer, and bottom `▶ PLAY TERA` bar).
- **Real Cache Deserialization Fix**: Added `null_to_default` serde deserializer in `crates/datacenter` for nullable JSON fields (`StageDurationsMs`, quest/work-object lists, strings) emitted by the C# cache; verified `tera-server --managed` boots cleanly against the local `data/game_data/` cache (`Registered 96 packet handler routes`, listening on TCP).
- **DataCenter Maintenance CLI (`crates/datacenter`)**: Ported UTF-16LE in-place string patcher with `.orig.bak` backup and structural parse verification (`find-string`, `patch-datacenter`, `restore-datacenter`).
- **Verification**: `cargo fmt --all -- --check`, `cargo build --workspace --locked`, `cargo test --workspace --locked` (**34 Rust tests**, including 19 encrypted server tests and UTF-16LE patcher unit tests), and `cargo clippy --workspace --all-targets -- -D warnings` all passed with zero warnings.
- **Next step**: Live Windows desktop verification of `tera-launcher` + `tera-server` with unmodified `TERA.exe` (GF `115.02`) before retiring the .NET baseline.

## Rust combat, NPC simulation, quest markers, work objects, and timed effects (2026-12-02)

Rust now covers the core gameplay loop end-to-end with encrypted headless verification:
- **Quest dialogs & marker reconciliation**: Added per-NPC quest marker computation and live reconciliation (`S_SPAWN_NPC.QuestInfo`, `S_QUEST_VILLAGER_INFO`, `S_WORLD_QUEST_VILLAGER_INFO`) across world entry, quest acceptance, visit/delivery credit, turn-in, territory updates, and abandonment. Verified the full offer -> visit -> turn-in -> class-filtered reward -> level-up -> auto-chained follow-up flow over encrypted transport.
- **Combat, skills, XP, loot, and NPC simulation**: Ported `CombatCatalog` (`player_skills.json`, `npcs.tsv`, `spawns.tsv`, plus configurable `Npcs` rules), `WorldNpcs` with a 200 ms simulation loop (aggressive perception, chase, leash, retaliation attacks, death/respawn, loot expiry, and 2-second out-of-combat HP/MP regeneration), player skill casts (`C_START_SKILL`, `C_START_INSTANCE_SKILL`, `C_START_INSTANCE_SKILL_EX`, `C_START_COMBO_INSTANT_SKILL`, `C_START_TARGETED_SKILL`, `C_PRESS_SKILL`, `C_NOTIMELINE_SKILL`, `C_CANCEL_SKILL`, `C_NOTIFY_LOCATION_IN_ACTION`, `C_NOTIFY_LOCATION_IN_DASH`), cooldowns/stacks/MP costs, `C_SET_TARGET_INFO` (`S_SHOW_HP`), kill-quest objective credit, loot drops (`S_SPAWN_DROPITEM` / `C_TRY_LOOT_DROPITEM` / `S_LOOT_DROPITEM`), and player death/revive (`S_CREATURE_LIFE`, `S_SHOW_REVIVE_UI`, `C_REVIVE_NOW`).
- **Work objects, movies, and quest teleports**: Ported `work_objects.json` loading, `S_SPAWN_WORKOBJECT` / `S_SET_WORKOBJECT` / `C_PREPARE_WORKOBJECT` / `S_PREPARE_WORKOBJECT` / `S_PREPARE_DONE_WORKOBJECT` / `S_START_ACTION_SCRIPT` / `S_DESPAWN_WORKOBJECT`, movie triggers (`S_PLAY_MOVIE` / `C_END_MOVIE`), and atomic quest teleports (`S_LOAD_TOPO` + `QuestTravel`).
- **Skill learning, mounts, and timed abnormalities**: Ported `C_SKILL_LEARN_REQUEST` (`S_SKILL_LEARN_RESULT` + SQLite `character_learned_skills`), `S_MOUNT_VEHICLE` / `S_UNMOUNT_VEHICLE` / `C_UNMOUNT_VEHICLE` (with auto-dismount on combat cast and `!mount`), and timed abnormalities (`S_ABNORMALITY_BEGIN` / `S_ABNORMALITY_REFRESH` / `S_ABNORMALITY_END` via `!buff`).
- **Verification**: `cargo fmt --all -- --check`, `cargo build --workspace --locked`, `cargo test --workspace --locked` (**32 Rust tests**, including 18 encrypted server tests), and `cargo clippy --workspace --all-targets -- -D warnings` all passed with zero warnings.
- **Remaining migration targets**: GPUI launcher feature parity (settings, multibox, GM console), native parcel/mail & crests/glyphs, remaining maintenance/codegen tools, and Windows desktop client verification before cutover.

## Rust world interactions and territory quests (2026-12-02)

Rust now spawns configured merchant NPCs, assigns each dialog to its selected storefront, and rejects stale choices and contact outside range. Configured gathering has a timed, cancellable attempt and character-scoped respawn. Companion summoning uses registered inventory items and retires the actor on dismissal or lobby return. The encrypted world-interaction fixtures use temporary configuration and SQLite databases.

Rust accepts eligible territory quests and advances reach objectives on entry into configured areas. The fixture verifies prerequisites, explicit-start flags, crossing-only credit, transactional item changes, reconnect persistence, and completion when the quest declares `AutoComplete`. Additional quest triggers and marker reconciliation, NPC simulation and combat remain in progress. GPUI feature parity and desktop client verification are pending.

Current Rust source also implements configurable quest NPC contacts: quest offers, prerequisites, story text selection, visit and item/work-sample delivery credit, turn-in choices, final reward previews, class-filtered item rewards, progression updates, and auto-chained quests. `C_COMPLETE_QUEST` is routed as well. Configured actors expose optional dialogue text and banker/skill-list choices. This implementation has passed `cargo check --workspace --locked`; encrypted quest-dialog verification and a desktop comparison are still required. Remaining quest gaps include marker reconciliation and other scripted event types.

At the prior verified checkpoint, Rust formatting, workspace build, Clippy, and all 28 Rust tests passed; the .NET Release build and all 71 tests passed. This turn ran `cargo fmt --all -- --check`, `cargo build --workspace --locked`, and Clippy with warnings denied. Tests were not run for the new dialog path, so encrypted and desktop verification remain open. A managed headless Rust server previously loaded the local normalized catalog with a disposable database and exited cleanly on stdin closure.

The Rust incoming packet routes now live in `crates/server/src/handlers.rs`. Its registration macro binds each canonical opcode to the request packet type and handler group, with compile-time checks against `Packet::OPCODE`. Runtime startup reports the registration count and rejects duplicate routes. Rust formatting uses standard `rustfmt`, and the custom `tera-style` crate and alias have been removed.

## Benchmark integration and Rust merchant contracts (2026-12-02)

PR #5 merged after the Rust workspace, .NET build and tests, Codegen, crypto benchmarks and server benchmarks all passed. It adds Rust and .NET 9/10 benchmark harnesses, packet buffer reuse and Pike optimizations. Local release tests verified the Pike vectors, fragmentation and wire fixtures on the combined tree.

The Rust runtime routes native type 9 merchant contracts to the nearest configured in-range storefront. It prices both sides from server rules and settles inventory and gold in one SQLite transaction. Repeating a commit after the basket clears does not charge again. Leaving range closes the contract. The encrypted smoke verifies mixed baskets, stale selection rollback, insufficient funds, client identity checks and disconnect persistence. A persistence test covers full inventory rollback and use of a slot freed by a sale.

The storefront configuration uses `Storefronts` in `TERA_GAMEPLAY_RULES_PATH`. Headless tests supply custom storefronts and item IDs. Native desktop opening through NPC dialogue remains pending. Configured gathering and companion summoning are implemented in Rust; broader quest triggers, NPC simulation and combat remain in progress. Configured companion registration runs through item use, with encrypted coverage for exact-stack consumption, ownership, and one-time registration.

## Rust quest progression persistence and enchanting (2026-12-02)

Ported transactional quest acceptance, bounded objective credit, expected-step advancement, item consume/grant/restore effects, progression and travel persistence, final completion with follow-ups, and completion timestamps. Added database tests for stale and foreign objective events, reward rollback, and one-time completion. Enchanting now has an atomic exact-item database operation with configured material and gold costs, stale enchantment rejection, and cap validation. The transactional quest tests pass locally and the configured enchanting bridge has encrypted coverage. Quest triggers, NPC dialogs, and combat events remain pending.

## Rust inventory services and potions (2026-12-02)

Implemented atomic SQLite inventory/currency exchange, exact-stack sales, companion registration, and per-character gathering cooldowns with reward rollback. The Rust session now routes the two baseline health and mana potion IDs, validates stack ownership, saves HP/MP atomically with consumption, emits cooldown and vitals packets, and refreshes the inventory. Party vitals and visible peer HP are updated. Potion cooldowns use the baseline ten-second fallback and are session-local; catalog-derived cooldowns, other item effects, and merchant/gathering/companion network handlers remain pending.

Database rollback and ownership tests, encrypted potion and enchanting tests, and the reconnect tracker regression pass locally. The reconnect tests use explicit return-to-lobby acknowledgements. Codegen's README update now normalizes line endings to address the Windows generated-diff failure.

## Rust quest tracker persistence (2026-12-02)

The Rust implementation now stores each character's hidden quest tracker entries in the SQLite `character_hidden_quests` table. `C_TOGGLE_TASK_INFO_WINDOW` validates active quest ownership and commits the visibility change before sending the client acknowledgement. On character selection and initial quest snapshot, the server restores saved tracker visibility; quest abandonment removes its saved hidden entry. Encrypted multi-session regression coverage checks reconnect persistence, character isolation, show/hide toggles, and cleanup when abandoning a quest.

Quest tracker persistence merged in PR #1. The workspace passed formatting, tests and Clippy locally. Desktop checks remain pending.

## Rust migration

Rust now reads and mutates the existing SQLite inventory and warehouse rows through the game protocol. Current coverage includes listing, tooltips, move and swap, sort, deletion, catalog-defined equipment use, unequip, whole-stack warehouse deposit and withdrawal, and appearance refresh for nearby clients. It also reads saved quest progress, completed missions, tracker visibility and per-objective counts, supports abandonment of active owned quests, and sends learned, class and race-filtered skills.

Runtime data uses normalized cache files when available. The Rust reader can derive missing item metadata and class skill grants directly from the local GF DataCenter. A real-source comparison matched 624 class, race, gender and level combinations and 82,718 equipment levels common to both sources. A headless server started successfully with only the DataCenter and with the normalized cache. Merchant, enchanting, consumable effects, broader quest triggers and markers, combat, and NPC simulation still need migration and validation.

The Rust server now publishes and refreshes peer actors in both directions, forwards player movement, and despawns peers on departure. Set `TERA_SOLO_ZONES` for private zones. Chat, whisper delivery, SQLite-backed friend and block lists, and party invitations and roster updates are available in the Rust session loop. Initial party vitals combine saved values with the existing class base pools. Combat-driven updates, catalog-backed instance configuration and desktop UI confirmation are pending.

Rust formatting uses the official stable `rustfmt` tool. Run `cargo fmt --all` before committing. The custom `tera-style` crate, Cargo alias and spacing check were removed. CI checks rustfmt, runs tests and applies Clippy.

The owner requested a Rust port with a GPUI launcher. The transport now accepts opcode overlays through `TERA_OPCODE_MAP`. After encrypted login, the Rust server handles lobby, character selection, topology acknowledgement, spawn, basic movement, return to lobby, and client settings and visited-section persistence. The launcher can select and remember the client executable, start and stop a sibling Rust server, and show local online counts. The server stops on management pipe closure and saves the last accepted position of each active character. The DataCenter CLI can inspect local sheets and filter rows by an attribute.

Current evidence uses the C# test client and a disposable SQLite database. It covers populated lobby wire parity, the topology and spawn responses, movement restored on re-entry, the account and character settings and visited-section round trips, online counts and managed shutdown. GPUI compiles on Windows. The desktop launcher, client and gameplay need separate verification.

Gameplay currently runs on the .NET server. See the [migration roadmap](../ROADMAP.md#rust-migration).

## Current Setup
- **Repository:** `tera-server-emulator` (branch `main`, C# / .NET 9, AGPL-3.0). Machine-specific paths and local-only notes live in the gitignored `docs/LOCAL_NOTES.md`.
- **Target Client:** GF EU `115.02` x64 (`TERA.exe`, SHA-256 `9fe1a5d6e53a89cca11cb9ea8eb2378e89984edd202cd4ea7e5be0fa71534b95`), configured via `--client` / `TERA_CLIENT_EXE` and `TERA_DATACENTER_PATH`.
- **Server Capabilities:** `Tera.Server` defaults to `127.0.0.1:7801` and `http://127.0.0.1:7802/`. The source registers 2,156 mapped opcodes with **241** routes or send sites. Cache schema 31 keeps extracted fields separate from the server configuration for NPC phases, visual bindings, and work effects. The catalog also includes stationary village NPCs/merchants from `TerritoryData` (59 in zone `9827` Shadetree, 494 total), `VillagerMenu` service classification (849 NPCs), `CrestData`/`CrestCostData`/`Passivity` (1,087 glyphs), `PegasusRiderData`/`PegasusPaths` (230 flight routes), `ItemProduceRecipe`/`ItemExtractRecipe` (218 recipes), `EquipmentEnchantData` (1,238 enchant profiles), `InventoryExpansionCost`, `SkillPolishingList` (65 Apex entries), `SkillData` `PhysicalFactor`/`MagicalFactor`/`NextSkillId`, generic `ItemData` consumables, `EquipmentData`/`ItemData` combat stats & cooldowns, `Abnormality` buff/stat/HoT metadata, quest task completion abnormalities, skill `AnimSeq`/root-motion metadata, calibrated Fireball projectile range (`465u`), race-filtered level-1 passives, full `QuestCompensationData` item bags, and achievement reward items.
- **Latest Additions (2026-12-01):**
  - **Expanded DataCenter Extraction & Generalizations (`schema=30`)**: Extracted `VillagerMenu` services (wired native Shop/Bank/Skill Trainer buttons in `Dialogs.cs`), `CrestData`/`CrestCostData`/`Passivity` (wired real glyph point budget and per-glyph costs in `Progression.cs`), `PegasusRiderData`/`PegasusPaths`, `ItemProduceRecipe`/`ItemExtractRecipe` (wired into `!craft`), `EquipmentEnchantData`, `InventoryExpansionCost`, `SkillPolishingList`, `SkillData` `PhysicalFactor`/`MagicalFactor`/`NextSkillId` (wired into skill damage scaling), generic `ItemData` consumables (`POTION`/`CAMPFIRE`/`SKILLBOOK`/`TELEPORT`/`BOX`), and phased duplicate Anya variants (`827:106`/`109`).
  - **Client DataCenter String Patcher**: Added `DataCenterCrypto.PackBytes`, `DataCenterStringPatcher` (in-place UTF-16LE string pool replacement with structural parse verification and automatic `.orig.bak` backup), CLI commands (`find-string`, `patch-datacenter`, `restore-datacenter`) in `Tera.Codegen`, and `config/client_datacenter_patches.json` fixing Quest `59904` Emun's outdated Riding Skill dialog text.
  - **DataCenter Abnormalities, Quest Buffs & `ClientPatches`**: Extracted `Abnormality` definitions (`DurationMs`, `SpeedBonus`, `PowerBonus`, `EnduranceBonus`, `PeriodicHpDelta`, `TickIntervalMs`, `IsBuff`) into `abnormalities.json` (`schema=27`) and `CompleteAbnormalityId` on `QuestTaskInfo`; added `WorldHandlers.ApplyAbnormalityByIdAsync` (used by quest task completion and GM `!buff <id> [s]`); added declarative `ClientPatches` (`config/client_patches.json` / `TERA_CLIENT_PATCHES_PATH`, example in `config/client_patches.example.json`) supporting `QuestStepPatches` (items, abnormalities, bonus XP/gold) and `AbnormalityPatches`, with a built-in default restoring Stepstone Isle's `98270001` speed buff on Quest `59904` Task 2.
  - **Quest Tracker Toggle**: Added `C_TOGGLE_TASK_INFO_WINDOW` (18B, `Id`, `IsGroup`, `Show`, `ShowIndex`, `QuestType`) and `S_TOGGLE_TASK_INFO_WINDOW` (13B, `QuestId`, `DbId`, `Show`) with per-session `HiddenTrackedQuests` state in `PlayerState` and `S_QUEST_INFO.ShowTracker` sync so both "Remove from Quest Tracker" and "Add to Quest Tracker" work natively.
  - **Damage Numbers, XP Popup & Lobby Item Level Fixes**: Restored `OriginSkill` (`uint64`) in `S_EACH_SKILL_RESULT` to match GF `115.02` (`S_EACH_SKILL_RESULT.15`, `majorPatchVersion >= 110`); fixed `S_PLAYER_CHANGE_EXP` (`S_PLAYER_CHANGE_EXP.2`, 92 bytes: `GainedTotalExp` before `TotalExp`, `LevelExp = 0`, `MonsterGameId` + bonus/rest/VIP fields) so kills no longer display current total XP in the floating gain popup; shared `InventoryHandlers.ComputeEquipmentItemLevel` with `LobbyHandlers` so Character Select and in-game report identical DataCenter Item Level.
  - **Parcel, Enchanting, Schema Cleanup & World NPC Split**: Replaced all remaining `pad<4>` array placeholders in `client_services.prot`; added native Mail/Parcel UI handlers (`C_LIST_PARCEL`, `C_SHOW_PARCEL_MESSAGE`, `C_RECV_PARCEL`, `C_DELETE_PARCEL`, `S_*_PARCEL`); added native Enchanting UI (contract type `88`, `C_REGISTER_ENCHANT_ITEM`, `C_REQUEST_ENCHANT`) in `Handlers/Inventory/Enchanting.cs`; split `Handlers/World/Npcs.cs` (798 lines) into `Npcs.cs`, `NpcSimulation.cs`, and `NpcVisibility.cs`.
  - **Protocol & Services Expansion + Quest Refactor**: Replaced remaining `pad<4>` array placeholders in `S_SPAWN_USER`, `S_SPAWN_NPC`, and `S_DIALOG`; added native Bank/Warehouse UI (contract type `26`, `C_VIEW_WARE`, `C_PUT_WARE_ITEM`, `C_GET_WARE_ITEM`, `S_VIEW_WARE_EX`) in `Handlers/Inventory/Warehouse.cs`; extracted NPC dialogs into `Handlers/Quests/Dialogs.cs` with reduced DB queries on `OnNpcContact`; fixed `S_EACH_SKILL_RESULT` (removed phantom `OriginSkill` field), added `S_LOOT_DROPITEM` pickup animation, fixed Backstep/Evasive Roll `AnimSeq` & displacement, scaled vertical `HitCylinder` projectile checks (fixing Varkas), and added `S_CLEAR_WORLD_QUEST_VILLAGER_INFO`.
  - **Live Playtest Fixes (Logout/Exit/Unstuck, Backstep, Projectiles, Passives, NPC Root Motion, Quest Event Rewards)**: Added System Menu handlers (`S_PREPARE_RETURN_TO_LOBBY` + `S_RETURN_TO_LOBBY`, `C_CANCEL_RETURN_TO_LOBBY`, `C_EXIT` -> `S_PREPARE_EXIT` + `S_EXIT`, `C_CANCEL_EXIT`, `C_TELEPORT_TO_VILLAGE` Unstuck, `C_REQUEST_RET_VILLAGE_INFO`). Extracted `SkillAnimSeq` (`Duration`, `XyRate`, `ZRate`, `Distance`) and `RootMotionDistance` (`schema=23`), calibrated Fireball projectile range from `1800u` to `465u` (~18.6m), added Backstep `AnimSeq` + grace-window/root-motion fallback on `S_ACTION_END`, extracted racial/common passives (`class="Common"` with `race`/`gender`) into `S_SKILL_LIST`, sent NPC attack `AnimSeq` + root-motion end positions in `S_ACTION_STAGE`/`S_ACTION_END`, and updated `AdvanceStep`/`AdvanceQuestEventAsync` to grant step rewards and items atomically.
  - **Codegen, DataCenter Stats, Abnormalities & Native Merchant**: Added inline struct support (`StyleTransform`) in `PacketGenerator` and replaced remaining `pad<4>`/`pad<36>` schema gaps (`C_REQUEST_CONTRACT`, `S_SKILL_LEARN_LIST`, `S_EACH_SKILL_RESULT`, `S_ITEMLIST`, `S_SHOW_ITEM_TOOLTIP`). Extracted `EquipmentData`/`ItemData` attack/defense/impact/balance/itemLevel/coolTime (`schema=21`) and added per-class `ClassBaseStats` profiles for all 13 classes. Added abnormality stat modifiers, periodic HoT/DoT ticks, and peer AOI sync on `S_SPAWN_USER`. Added native NPC merchant contract type 9 (`C_STORE_BUY_ADD_BASKET`, `C_STORE_SELL_ADD_BASKET`, `C_STORE_COMMIT`, `S_STORE_BASKET`).
  - **Combat, Protocol & Appearance Audit Fixes**: Added `S_SHOW_HP.3` and `S_CREATURE_CHANGE_HP.6` (`AbnormalityId`), enforced NPC attack skill ranges, and aligned GF `115.02` client wire layouts (`C_USE_ITEM`, `C_UNEQUIP_ITEM` with auto-slot, `C_DEL_ITEM`, `C_PRESS_SKILL`, `C_CREST_APPLY`, `C_CREST_APPLY_LIST`, `C_COMPLETE_QUEST`, `C_SOCIAL`, `C_ANS_QUEST_SHARE`, `C_ACCEPT_CONTRACT`, `C_REJECT_CONTRACT`). Fixed equipment slot mapping (`underwear=11`, `belt=20`, `style_foot_print=21`), unified `CharacterAppearance` across `S_LOGIN`/`S_SPAWN_USER`/`S_GET_USER_LIST`/`S_USER_EXTERNAL_CHANGE`, and fixed `LobbyHandlers.ComputeAchievementPoints`.
  - **Architecture & Folder Refactor**: Split `GameDataCatalog` extraction into `Tera.DataCenter/Catalog/`, extracted `IPlayerServicesStore` (removing concrete SQLite downcasts), replaced all 9 circular `Attach*` setters in `GameServer` with `WorldHooks` and constructor injection, extracted `CharacterPersistence` into `Tera.Server/Session/`, and reorganized dot-suffix partial files into domain folders (`Handlers/{World,Combat,Inventory,Quests}`, `Database/Inventory`, `DataCenter/Catalog`).
  - **Persistence, Social & Timed Effects**: Enforced SQLite `WAL`, `foreign_keys`, and `busy_timeout` PRAGMAs across all stores via `SqliteDatabase.OpenConnection()`, injected `ICharacterSettingsStore` directly into `WorldHandlers` and `CombatHandlers`, routed `C_CHAT` by channel, broadcast `S_PARTY_MEMBER_CHANGE_HP`/`S_PARTY_MEMBER_CHANGE_MP`, persisted visited sections (`character_visited_sections`), moved abnormality and campfire expiration onto the simulation loop with refresh/death cleanup, and supported revive types `0/3`.
  - **DataCenter quests**: Permits configured territory starts, explicit scripted effects and prerequisite-linked follow-ups. Unknown effects remain at the active step. The later Stepstone quests still need their declared triggers and effects. [Gameplay fidelity audit](STATUS.md#gameplay-fidelity-audit)
  - **Multiplayer, Combat & Protocol Fixes**: Peer reappearance uses ordered despawn and spawn packets. Cooldown updates and rejections use packed action skill IDs. Ambient critters use terrain-relative GF territory data. The server sends completed mission history and exposes the correct NPC for the saved toy delivery.
  - **Avalonia `Tera.Launcher`**: Native Avalonia UI 11.2.5 (`net9.0`) with 1–4 client windowed multiboxing (`SCREENMODE=2`, primary-monitor clamping).
  - **Verification**: Release build succeeded with zero warnings and errors. The suite passed all 67 tests, including 58 protocol tests.
- **User Preference:** Never launch `TERA.exe` / `Tera.Launcher` from the agent's non-interactive background session (the game window does not appear on the user's desktop). The user launches `Tera.Launcher` from their own desktop PowerShell.

## Shadetree Instance Entry and NPC Perception on 2026-12-02

- The desktop screenshots show two Tiaran Sapling nameplates before watering and no active objective after arrival in Shadetree. Work object `81818` now supplies the interaction on its own. The optional marker NPC is no longer spawned as a separate contact alias.
- Finishing `59905` now starts `59906` on entry to the private Shadetree instance. The configured start territory, movement objective, guard contacts, Argon wave, boss, movie and return use the existing quest runtime. An eligible character already saved in the instance can receive the first objective on login. Desktop verification of the full boss scene remains open.
- Configured NPC perception uses the alert and view cones from the world content. A hostile NPC can turn and watch without initiating combat. When it selects a player for combat, the server sends `S_NPC_TARGET_USER` to that player and clears it when the target changes or combat ends. The local import added 6,959 profiles with matching GF shapes and consistent authored perception.
- Encrypted GF catalog smokes verified the sapling transition, a saved character past the entrance, the first objective and guard contact, restoration of the Argon wave and boss phases, and the final movie, return and reward. Varkas turned at 271 units and marked the player inside its 250-unit view radius. The Release build succeeded with zero warnings and all 71 tests passed.

## Declarative World Content on 2026-12-02

- Server startup applies `config/world_content.json` over the schema-31 GF catalog. The optional local importer writes `data/world_content.local.json` and the server loads it automatically when present. An explicit `TERA_WORLD_CONTENT_PATH` selects a different configuration. See the [configuration reference](ARCHITECTURE.md#local-gameplay-rules).
- The local import added 809 NPC phases and 30 work definitions. It left out 338 NPC phases whose shapes, quest steps, or quest actor roles could not be matched. The combined configuration covers 33 work definitions with 12 teleports, four item grants, 17 NPC spawn effects, and one weighted area abnormality alternative.
- The Release build succeeded with zero warnings and all 69 tests passed. Encrypted tests cover independent visibility, visual contact, departure scripts, saved arrival heading, fixed grants, triggered NPC spawns, and area effects. GF catalog smokes verified the doll, sapling, and tree teleports, the earlier doll phase, an imported NPC spawn, and an imported item grant. Desktop verification of visuals and effect timing remains open.

## Combat and Tutorial Data Audit on 2026-12-02

- The schema-30 GF catalog gives Varkas attack ranges of 62 to 92 units. The encrypted smoke started 180 units away with local aggression enabled and observed a landed attack, matching damage and HP messages, and a 53-byte `S_CREATURE_CHANGE_HP` packet. `C_SET_TARGET_INFO` returned Varkas's current and maximum HP through `S_SHOW_HP`. Rendered HP and damage feedback still need GF desktop verification.
- GF quest `59904` grants XP and copper at task 2 and a class weapon at turn-in. The encrypted smoke confirmed that submitting the quest at Emun persists the Sorcerer weapon. Emun's old dialogue mentions a mount. GF places the Bay Gelding and Tulpar books in `59911`, whose remaining events are tracked in the roadmap. The dialogue correction is available as an opt-in client string patch.
- NPC phase defaults and work-object effect bindings supply fields missing from the GF client export. Visible actors, interactable work objects, and teleport destinations have independent records. Preserve those distinctions when moving defaults into declarative content. [Protocol evidence](PROTOCOL.md#npc-phases-and-work-object-effects)
- Release build succeeded with zero warnings and errors. The suite passed all 69 tests, including 59 protocol tests.

## Native Mapping Follow-up on 2026-12-01

- Instance and combo casts validate their linked endpoint and target lists. The projectile resolver associates launch IDs with the caster and zone visit. It accepts a hit report only for the reachable collision selected by the server, with a timed fallback and one terminal result per launch. Dash corrections respect configured world blockers.
- Quest journal snapshots clear old kill markers when an objective completes. Compound objectives keep unfinished targets and active quests for the same player. Surviving NPCs and other players' progress remain independent.
- Quest work objects dispatch their GF action scripts and resolve explicit teleport IDs when available. `81813` resolves the GF teleport zone through `5990200` and takes its coordinates from the matching next task. The goats have per-character visibility through the task window. GF catalog smokes verified the doll script and zone transition and confirmed the goats disappear after completion while the moles remain.
- The headless tests cover the updated wire and quest state. Retest rendered markers, projectile reports, action scripts, and phase changes on desktop after restarting onto schema 19. [Protocol evidence](PROTOCOL.md#native-mapping-follow-up)

## Projectile and World Mapping Audit on 2026-12-01

- The GF instance and combo cast schemas have separate linked lists for target and endpoint data. Before the follow-up, their handlers used the fixed cast origin and heading. The direct and extended cast paths already used a destination.
- The latest desktop process started with cache schema 18. The earlier smoke confirmed packet flow and quest travel. Desktop projectile visuals, actual dash reports, and the repaired doll remain open for observation.
- Local mapping notes record the work-object dispatch, explicit teleport effect, independent NPC quest phase, and ambient spawn settings. Explicit catalog entries can supply effects and phases omitted from the GF client data.

## Fireball, Backstep and Anya's Doll on 2026-12-01

- Both desktop characters had reached quest `59902` task 9. Work object `81813` uses a transparent mesh in GF. The visible repaired doll is NPC `599:202`. A configurable work-object visual binding phases the NPC by the work object's task window and routes contact to the same interaction as the transparent object.
- Fireball's `Bullet` row supplies the native visual skill, detach time, and flight time. The server uses one collision along the projectile path. The current calibrated category is Fireball. Other categories need range and collision evidence. Parsed area target caps also apply to direct impacts.
- Action and dash movement requests use the same validated update path. The action end uses the accepted position. The goats near Sticky Grass are present in the GF territory data and retain their noncombat villager flag. The moles remain passive combat targets.
- The GF catalog smoke verified one Fireball hit, a Backstep end at the reported position, the ten goat spawn flags, and reaching zone `9827` through the doll. Desktop projectile and doll rendering and the client-generated Backstep request still need a retest. [Protocol evidence](PROTOCOL.md#projectile-dash-and-work-object-evidence)

## Second Desktop Retest on 2026-12-01

- Both desktop clients were connected to the previous fix and the same zone. The follow-up corrects the peer spawn transform widths, sends the full party roster with a stable party ID, and validates all linked entries in quest abandonment requests.
- The GF catalog places the task 3 work objects away from the task header position. Quest markers now point to their actual locations. Torn Zo-Zo is visible only during task 4. A disposable encrypted session with GF DataCenter revision `387463` interacted with the object at the marker, advanced to task 4, and abandoned the active quest.
- GF cast variants use an eight-byte prefix before their fields. The padded skill learn request now acknowledges a granted passive without charging. The real-catalog session verified the level 1 Sorcerer passive and a 5,000 ms timer with rejection of an immediate recast. The roster, spawn offsets, and private combat drops passed headless tests.
- Capture traffic at the **Add to Quest Tracker** click. The GF journal and task tracker movies expose separate native callbacks for adding and removing tracked entries. The retained trace has no confirmed corresponding network request. Retest both peer views, the party panel, the task object, passive labels and the cooldown sweep in GF after restarting the local server. [Follow-up protocol evidence](PROTOCOL.md#desktop-follow-up-evidence)

## Desktop Regressions on 2026-12-01

- The user saw one-way peer visibility, missing cooldown sweeps, low or untargetable critters, missing story completion, and a stuck toy delivery. Both desktop sessions were in zone 5. Their persisted characters had completed `59901` and reached `59902` task 8 with the repaired toy. The previous visibility filter only allowed the requested delivery template from task 9.
- World publication, removal and peer reconciliation share the same lock. Scene notifications and the first valid movement rebuild an affected receiver's peer actors. On re-entry the journal receives completed missions after the quest clear. GF cache schema 16 places 31 moles and 10 goats in zone 5 using their small territory fences. [Protocol evidence](PROTOCOL.md#desktop-regression-evidence)
- Encrypted regression tests verify both peer directions, cooldown flags and rejected releases, passive critter damage, persisted mission history and delivery. A disposable run with the actual GF DataCenter completed `59902` from the saved gathering step and reported `59901` and `59902` in the completed history. Desktop rendering and visible cooldown sweeps await a two-client retest after the running server is restarted.

## Gameplay Runtime Implementation on 2026-12-01

- Added reusable territory starts, explicit movie and teleport steps, per-visit solo world spaces, and timed quest encounter phases with cleanup. Unknown steps stay active. Quest travel and step changes commit together, and completion commits inventory rewards and automatic follow-ups.
- Cache schema 15 reads quest reward groups and skill impact timelines. Added server-resolved projectiles, configurable shared cooldowns, NPC aggression and ordered attacks, obstacle navigation, XP and loot rules, pickup reservations, and nearby party credit.
- Configured services now support gathering, recipes, merchants, companion registration and follow behavior, revive destinations, upgrades, vaults, and broker settlement. Service commands and opt-in config are documented in [Local gameplay rules](ARCHITECTURE.md#local-gameplay-rules).
- The GF DataCenter schema-15 export and reload verified 2,591 quest definitions and 1,688 normal compensation groups. The export contains multiple impact times for 15,374 player skill rows and 13,421 NPC skill rows.
- GF custom effect parameters and native service panels still need desktop evidence. The test content is synthetic and the shipped client was not launched in this session. [Protocol evidence](PROTOCOL.md#gameplay-fidelity-evidence)

## Gameplay Fidelity Audit on 2026-12-01

- Both installed GF client file hashes matched [Status](STATUS.md). A fresh schema-14 catalog export found 2,822 unsupported tasks in 1,619 quests. In `59906`, GF defines a territory start, a different territory objective, a movie, and a teleport. The current reader and handler skip those effects, and the world initializes the encounter's combat spawns as shared zone NPCs.
- Prioritize `59906` event dispatch, solo encounter state, timed spawns and cleanup, then the remaining tutorial quest types. Exercise two clients and reconnect at a phase boundary. Compare the movie and destination with a GF desktop trace. [Roadmap](../ROADMAP.md#phase-6--gameplay-fidelity)
- The audit also identified missing projectile launch state, per-hit targeting, GF quest reward payouts, and native merchant and companion flows. Both the audit baseline and `1af4a4f` built in Release with zero warnings and errors, and all 41 tests passed on each. Commit `1af4a4f` updated arbiter invite acceptance, peer resynchronization, and ambient critter roaming. [Protocol evidence](PROTOCOL.md#gameplay-fidelity-evidence)

## Latest Work on 2026-12-01

- Live GF `115.02` desktop testing in zone `9827` surfaced six immediate fixes that were implemented, unit-tested, and deployed:
  1. **Duplicate Anya NPCs (`827:100` vs `827:105`)**: Added per-session `AppearQuestId`/`HideQuestId` NPC visibility filtering in `GameDataCatalog`, `QuestHandlers`, and `WorldHandlers.Npcs` (also phasing Edmund White `827:222`/`242`/`223` cleanly across `59902`–`59905`).
  2. **Cooldown bar reset on spam click**: Stopped resending `S_START_COOLTIME_SKILL` when `TryStartCooldownAsync` rejects a cast (`S_CANNOT_START_SKILL` only).
  3. **Prematurely cut-off player skills**: Extracted GF `115.02` `SkillData` `<StageList>` durations into `PlayerSkillInfo.StageDurationsMs` (e.g., Glaiver `10100` = `505 ms`, `60100` = `1030 ms`, `140100` = `944 ms`) and replaced the hardcoded `400 ms` `S_ACTION_END` with multi-stage playback.
  4. **Missing mob attack animations & 64-bit `skillid` crash fix**: Indexed real NPC attack skill IDs from `SkillData` (`npc_skills.json`, e.g., `827:5017` Ghilliedhu) and broadcast `S_ACTION_STAGE`/`S_ACTION_END` using the Patch 74+ 64-bit `skillid` layout (`(1UL << 32) | (1UL << 28) | ((hz & 0xFFF) << 16) | (skillId & 0xFFFF)` — bit 32 is the `npc` flag; bit 30 caused an invalid `type = 5` crash).
  5. **HP/MP regeneration**: Added a 2-second vitals tick in `WorldHandlers.Npcs` (out-of-combat HP regen after 5s + continuous MP regen).
  6. **Blank/bugged inventory slot**: Removed legacy Campfire item `600` (absent from GF `115.02` DataCenter) from `SqliteInventoryStore.EnsureStarterItems` and cleaned it from `data/tera.db`.
- Build succeeded with zero warnings/errors and all **36 tests** pass (`Tera.Crypto.Tests` 7, `Tera.DataCenter.Tests` 2, `Tera.Protocol.Tests` 27).
- Follow-up live playtest on build `20261201-110440` identified six remaining gameplay fidelity gaps, all investigated and added to [Roadmap](../ROADMAP.md):
  1. **Skill range too large**: `FindCombatTargets` uses a fixed `380`-unit 360° sphere instead of `SkillData` `<AreaList>` radius/angle and does not handle `C_NOTIFY_LOCATION_IN_ACTION` (43184).
  2. **Tutorial XP too high**: Monster XP (`level * 120`) and level curve (`level * 500`) are hardcoded instead of reading `NpcData` XP and `UserExpData`.
  3. **Position not saved on crash/server restart**: `SaveWorldState` only runs on graceful disconnect (`LeaveWorldAsync`); needs periodic throttled persistence and shutdown flush.
  4. **Hotbar items unusable**: `C_SAVE_CLIENT_USER_SETTING`/`S_LOAD_CLIENT_USER_SETTING` and `S_START_COOLTIME_ITEM` are not implemented yet; hotbar item click behavior needs live packet capture and handling.
  5. **Missing damage taken/given VFX**: Mob retaliation omits `S_EACH_SKILL_RESULT` (no incoming damage numbers/flinch), player hits fire at `t = 0` instead of `<Targeting time="...">`, `S_USER_STATUS` combat stance is not sent, and characters lack equipped starter weapons.
  6. **Enemy telegraphs appear too early / vanish too fast**: Mob retaliation deals damage immediately at `t = 0` and ends `S_ACTION_END` after a fixed `850 ms` instead of matching `NpcSkillData` stage durations and `<Targeting time="...">`.
- Earlier on 2026-12-01: The GF desktop client resumed the saved Sticky Grass step on build `20261130-235336`, cancelled one collection attempt, gathered on retry, used Needle and Thread, completed `59902`, and entered zone `9827`. SQLite records completion for the existing character. Nine 44-byte bag drag requests each caused a bag refresh. Dialog page events and selections were observed in the client trace.
- The new build supports the solo kill and village movement objectives in `59903` and `59904`. At the existing character's arrival point, NPC `827:105` offers `59903`. Prior kills before acceptance did not advance an active quest. Use the marker on this NPC to accept the next mission. [Protocol evidence](PROTOCOL.md#npc-dialogue-collection-and-inventory-movement)
- Build and all 34 tests pass. Encrypted loopback covers slot swaps, sorting, collection cancellation and retry, recipe material consumption, work-object travel, and territory altitude checks. A separate encrypted run with the real GF catalog and a disposable database completed `59902`, `59903`, and `59904` in sequence.

## Latest Work on 2026-11-30

- The desktop test exposed missing effective cooldowns on redirected Glaiver casts and a missing overhead marker at Anya on mission `59902`. The updated build resolves default skill redirects, spends MP on accepted casts, models immediate dodge invulnerability, and sends mission marker values. GF requests also confirmed the 24-byte skill cancellation and 20-byte shop cancellation layouts. Build succeeded with zero warnings and errors and all 32 tests passed. [Cooldown and marker evidence](PROTOCOL.md#skill-cooldowns-and-npc-quest-markers)
- The GF desktop client reconnected to build `20261130-233143`. The server sent marker 11 for Anya (`599:122`), emitted MP and cooldown updates on accepted Glaiver casts, and rejected seven early recasts in the observed trace. The trace verifies packet delivery and server enforcement. Visual cooldown and marker rendering await confirmation.

- Documented wire offsets for native store category, product, tag, item-ID, and subproduct messages. The installed GF `115.02` store movies confirm tabs, filters, item details, and pagination callbacks. Dressing Room provides the separate style preview flow. See [Native store wire layouts](PROTOCOL.md#native-store-wire-layouts) for offsets and style-purchase/companion request layouts.
- Added `!tikat` to send a server-initiated type-63 contract with empty options and catalog. The loopback test confirms cancellation of the preceding contract, the new type and ID, and the complete empty stream. The solution built with zero warnings and errors and all 30 tests passed. Desktop rendering and the product field semantics remain to verify.

- Live desktop testing of `/shop` confirmed Awesomium rendering and real-time item delivery (`183867` Riding Skill: Arctos, `155584` Pet) into SQLite inventory, and surfaced two client compatibility bugs:
  1. **`C_USE_ITEM` 83-byte layout**: GF `115.02` sends an 83-byte `C_USE_ITEM` packet with `ItemId` at offset `+20 (0x14)` and `DbId` at offset `+24 (0x18)` (+8 bytes compared to `C_USE_ITEM.3.def`). Updated `InventoryHandlers.OnUseItem` to decode both 83-byte and 75-byte layouts, mount vehicles directly via `ItemData.linkSkillId -> SkillData.<Mount vehicleId>`, consume potions/food, equip costumes into proper style/equipment slots, and notify cleanly for pets.
  2. **Class/Level 1 skills**: `GameDataCatalog` previously filtered `SkillData` by `id % 100 == 0`, excluding `Glaiver` (Valkyrie) skills ending in `99` (`10199`, `60199`, `140199`, `160199`). Cache schema 4 now indexes `DefaultSkillSet` and `SkillGetConList` per class and unlocks all active/passive skills for `level <= character.Level` on world entry and `!level`.
  3. Added `!dress` GM command to open the native 3D Dressing Room (`S1UI_StyleShop.gpk`, contract type `77`) directly from chat. Build succeeded with zero warnings/errors and all 30 tests passed.
- Investigated shop catalog sources in the installed GF `115.02` `DataCenter_Final_EUR.dat` (v387463): Gameforge's **TERA Shop** (`C_SHOW_AWESOMIUMWEB_SHOP`) was publisher-hosted externally, whereas the client DataCenter contains 536 curated `VIPShop` entries (with official quantities, token prices, mounts, pets, costume boxes, and consumables) and 1,248 `StyleShopItemList` Dressing Room entries, backed by `ItemData` and `StrSheet_Item`.
- Added `ShopCatalogItem` and DataCenter cache schema 3 (`data/game_data/shop_items.json`) indexing **1,337 deduplicated named GF `115.02` shop items** across Costumes (664), Weapon Skins (266), Mounts (146), Boxes & Emotes (114), Accessories (84), Pets (37), Consumables (25), and Other (1).
- Implemented an ES5/Awesomium-compatible local **TERA Shop** UI at `http://127.0.0.1:7802/shop` (`LocalShopPage.cs`), `GET /api/shop/catalog`, and `POST /api/shop/buy` (delivers catalog items directly into the online character's SQLite inventory, refreshes `S_ITEMLIST`, and posts a system chat confirmation). `S_SHOW_AWESOMIUMWEB_SHOP` now passes `?player=<CharacterName>` so the embedded browser binds directly to the active character.
- Added unit and encrypted loopback tests covering `shop_items.json` cache roundtrip and HTTP `/shop` + `/api/shop/catalog` + `/api/shop/buy` live inventory delivery. Build succeeded with zero warnings/errors and all **30 tests** passed.
- Earlier on 2026-11-30: The desktop client interacted with Tiaran's Root and reached the delivery step. The tracker showed zero samples, and Glennock's dialog showed unresolved shortcut labels. The installed GF movie confirmed that `#` introduces a keyboard shortcut. The installed DataCenter confirms that the bark is a quest flag and that root template `81809` uses motion `78`.
- Implemented corrected 28-byte dialog selection, catalog titles, a single-quest prerequisite check, objective counters, collection motion, and the empty native store product stream. The real-catalog smoke confirmed one bark sample in the tracker packet, delivery to Glennock, and persistent quest completion. All 28 solution tests passed, and the build had zero warnings or errors.
- After deployment, the original GF client selected the turn-in button, completed `59901`, and accepted `59902`. The restart preserved the existing character and bark sample. SQLite confirmed completion and a timestamp, and the live trace shows the level-up and refreshed achievement list.
- Added local empty-catalog replies and cancellation support for type-`63` native store and type-`77` style contracts, passing all 28 tests. The user confirmed that the observed web shop request came from **TERA Shop**. Separate GF activation requests for Tikat Shop and Dressing Room are still pending.

## Earlier Client Panel Work on 2026-11-30

- The official desktop trace verified login, world entry, skill starts, and NPC contact. It also showed a dialog event followed by the old server's automatic close, container requests from an inventory showing `0/0`, and unhandled coupon and claimable-item requests.
- Implemented `S_DIALOG.5`, retained dialog state across the client event, and based NPC spawn marks on active and available quests. The inventory route now initializes `S_INVEN_USERDATA`, returns the requested container, and includes equipped SQLite records in the local login appearance.
- Added DataCenter-driven work objects and linked quest-sample delivery. An encrypted smoke test with the real DataCenter and a disposable database completed quest `59901` and reported achievement `5991` with its timestamp. Added calendar replies and a read-only local shop entry point. Product purchases and full event services remain open.
- Build and all 28 tests passed. After the restart the desktop client reconnected and completed world entry at its saved position. The server sent inventory metadata, the achievement list, and three work-object spawns for the active bark step. The loopback shop endpoint returned HTTP 200.
- The desktop client sent a 28-byte `C_DIALOG` packet during the retest. The current decoder expects a 20-byte packet and read an out-of-range button index. See [First Login and Client Panels](CLIENT_UI.md) for the remaining checks.

## Earlier NPC and Quest Work on 2026-11-30

- The rebuilt local catalog contains 2,591 quests and 7,094 tasks. It recognized 3,082 single-NPC visit tasks and 980 targeted or grouped kill tasks. Progress follows the declared targets and task links. Object actions, delivery, other task types, and quest prerequisites still need implementation. The old generic quest counters carry no evidence of completed DataCenter objectives.
- A shared NPC simulation manages chase, retaliation, return to spawn, and respawn. Movement and NPC death packets go to players tracking that NPC, and respawns use the same game ID. Chase uses straight-line movement and a 1,400-unit leash. Navigation and collision remain open.
- Headless tests confirm player death and in-place revive type 0, plus equip and unequip acknowledgements and persisted item IDs. The equipment route currently uses slot 1. Native equipment appearance/stats and actual revive destinations remain open.
- All 26 tests passed and the solution built with zero warnings and errors. The latest server regenerated `data/game_data/quests.json` from the local client file and answered the GM status endpoint. The official client had no connection to the new server at this smoke check.
- A separate encrypted test client used the real catalog on port 17801 with a disposable SQLite database. It received six spawns on entry, contacted the task 1 NPC for quest 59901, read back task 2 in SQLite, and received the lobby return packet.
- The generated opcode registry reports active source routes separately from ignored requests, schema-only entries, and mapping-only entries. See [Protocol](PROTOCOL.md#6-npc-revive-and-equipment-evidence) for Ghidra search evidence and community definition links.

## Previous Session on 2026-11-30

- Session phases gate lobby, loading, and world handlers. A selected character stays reserved until lobby return or disconnect. Peers see the character after `C_LOAD_TOPO_FIN`, including on same-zone reloads. Leaving cleans up party membership and saves position, vitals, XP, and money together.
- Skill completion uses the caller's action ID and zone visit. Loot claims are limited to the current zone and 450 world units, with award persistence before the drop disappears. Inventory writes respect container capacity, and starter items are granted once. Quest completion requires objective progress and persists its reward in the same transaction.
- Both client and server packet headers honor configured opcode overrides. The packet schemas remain scoped to GF `115.02`.
- `dotnet build TeraServerEmulator.sln` produced zero warnings and errors, and all 24 tests passed. Four new encrypted loopback tests cover the world session lifecycle, party cleanup, concurrent loot pickup, quest rewards, and wire opcode overrides.
- The headless server loaded the existing SQLite data and 42,002 DataCenter spawns, and the GM status request returned successfully. The new gameplay changes were checked with synthetic clients. The official desktop client had no connection to this server at the time of the smoke check.
- Both shipped file hashes match `STATUS.md`. Ghidra decompiled the packed executable's entry routine and found zero matching names for the four queried packet labels in its defined-string inventory. See [Protocol evidence](PROTOCOL.md#5-client-evidence-and-headless-coverage) for scope and evidence IDs.

## Earlier Findings and Implemented Systems (2026-11-30)
1. **Unmodified `TERA.exe` (GF `115.02`) boots cleanly through WebView2 `Tera.Launcher`**:
   - Win32 hidden window (`LAUNCHER_CLASS` / `LAUNCHER_WINDOW`) handles `WM_COPYDATA` events `1`, `3`, `5`, `7`, `1000` and returns `TRUE (1)`.
   - `TeraEmu-115.02` appears in Server Selection and completes Pike stream cipher handshake + character lobby/creation (`data/tera.db`).
2. **DataCenter v387463 decrypted & indexed**:
   - Cached local TSVs (`data/game_data/`, gitignored): 102 class skill sets, 25,979 NPC templates, 42,002 official world spawns, 2,591 quests.
3. **Combat, Mob Lifecycle, XP & Leveling**:
   - `SpawnedNpc` tracks runtime HP, alive state, aggro target, and 15-second automatic respawn.
   - `CombatHandlers` supports `C_START_SKILL`, `C_START_INSTANCE_SKILL`, `C_START_COMBO_INSTANT_SKILL`, `C_START_TARGETED_SKILL`, `C_PRESS_SKILL`, `C_NOTIMELINE_SKILL`, and `C_CANCEL_SKILL`.
   - Applies level-scaled damage + crits, broadcasts `S_EACH_SKILL_RESULT`, `S_CREATURE_CHANGE_HP`, `S_NPC_STATUS`, `S_BOSS_GAGE_INFO`, mob death (`S_DESPAWN_NPC` Type=5), XP (`S_PLAYER_CHANGE_EXP`), automatic level-up (`S_USER_LEVELUP` + `S_PLAYER_STAT_UPDATE`), and throttled mob retaliation + player death (`S_CREATURE_LIFE`).
   - Persists `Level`, `Exp`, `Hp`, `Mp`, and `Money` in SQLite (`SqliteCharacterStore.UpdateProgression`).
4. **Persistent Inventory, Equipment, Potions & Loot Drops**:
   - `SqliteInventoryStore` persists container 0 (inventory) and container 14 (equipment), auto-seeds starter potions, supports stacking, moving/swapping, equipping/unequipping, and deletion.
   - `InventoryHandlers` handles `C_SHOW_ITEMLIST`, `C_USE_ITEM` (potions + equip), `C_UNEQUIP_ITEM`, `C_MOVE_ITEM`, `C_DEL_ITEM`, `C_TRY_LOOT_DROPITEM`, and spawns gold/potion drops (`S_SPAWN_DROPITEM`) on monster kills.
   - Added GM commands `!give <itemId> [qty]` and `!gold <delta>`.
5. **Multiplayer Visibility (`S_SPAWN_USER`) & Zone Sync**:
   - `WorldHandlers.OnLoadTopoFin` mutually spawns peer players in the same zone using `S_SPAWN_USER`; `TeleportAsync` and disconnect broadcast `S_DESPAWN_USER`.
6. **Persistent Quests (`SqliteQuestStore` & `QuestHandlers`)**:
   - NPC dialogs offer available quests and turn-in-ready quests; `C_DIALOG` accepts/completes quests, `CombatHandlers` post-kill hooks increment objective progress (`S_QUEST_INFO`), and completion awards persisted XP & gold. Supports `C_CANCEL_QUEST` and `C_COMPLETE_QUEST`.
7. **Social Systems (Whispers, Party & Friends)**:
   - `PartyManager` + `SocialHandlers` implement `C_WHISPER`/`S_WHISPER`, party management (`C_LEAVE_PARTY`, `C_DISMISS_PARTY`, `C_BAN_PARTY_MEMBER`, `S_PARTY_MEMBER_LIST`, `S_PARTY_MEMBER_STAT_UPDATE`, `!party <player>`), and persisted friends (`SqliteFriendStore`, `C_UPDATE_FRIEND_INFO`, `C_ADD_FRIEND`, `C_DELETE_FRIEND`, `S_FRIEND_LIST`).
8. **Spatial AOI, Cinematics, Mounts, Abnormalities & Campfires (adapted from `tera-arise` architecture)**:
   - `ZoneSpatialIndex` cell-based spatial grid dynamically streams official DataCenter NPC/monster spawns (`S_SPAWN_NPC` + `S_QUEST_VILLAGER_INFO`) and despawns out-of-range NPCs as players walk across zones.
   - Fixed DataCenter Korean quest start-NPC tag parsing (`<발생조건><NPC대화 __value__="hz,tid">`) so Stepstone Isle NPCs (`599,121` etc.) offer official quests (`59901`, `59902`), auto-starts Stepstone intro cinematic (`S_PLAY_MOVIE` `3001` = `A_Island_SC01.bik`) + `#59901` for fresh characters.
   - Added mounts (`S_MOUNT_VEHICLE`, `S_UNMOUNT_VEHICLE`, `C_UNMOUNT_VEHICLE`, `+130` run speed bonus, `!mount`), abnormalities (`S_ABNORMALITY_BEGIN`, `S_ABNORMALITY_REFRESH`, `S_ABNORMALITY_END`, `!buff`), and interactive campfires (`S_SPAWN_BONFIRE`, `S_DESPAWN_BONFIRE`, item `600` & `!campfire`).

## Next Investigation Target
1. Retest kill markers on surviving NPCs, Fireball, Backstep, and the doll work script on schema 19. Continue the two-client checks for peers, party, visible cooldowns and passive labels. Record any client request at the Add to Quest Tracker click.
2. Establish the GF desktop event parameters for `59906`. The generic runtime now verifies solo isolation, event scheduling and persisted travel with original test definitions. [Roadmap](../ROADMAP.md#phase-6--gameplay-fidelity)
3. Exercise `59903` and `59904` end to end in the GF desktop client. Retest implemented combat timing, hotbar usage, and NPC attack feedback. Continue with per-hit combat and the remaining tutorial quest effects.
4. Confirm native Tikat Shop / Dressing Room activation and validate one category and one product before streaming the full catalog. See [First Login and Client Panels](CLIENT_UI.md).
