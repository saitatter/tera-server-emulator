# Session Handoff

Keep this file at or under 200 lines. Older sessions live in git history (and, on the owner's machine, in the gitignored `docs/SESSION_HISTORY.local.md`). Commit handoff and doc updates together with the feature, fix or refactor they describe, never on their own.

## Current setup

- Rust workspace only (Rust 1.93+, edition 2024, AGPL-3.0); the C# solution is retired. Build with `cargo build --workspace --locked`, verify with `cargo test --workspace --locked` and `cargo clippy --workspace --all-targets --locked -- -D warnings`.
- Target client: GF EU `115.02` x64 `TERA.exe`, SHA-256 `9fe1a5d6e53a89cca11cb9ea8eb2378e89984edd202cd4ea7e5be0fa71534b95`, set through `--client` / `TERA_CLIENT_EXE` and `TERA_DATACENTER_PATH`.
- `tera-server` listens on `127.0.0.1:7801` with the status port `7802`; `tera-portal` serves the HTTP portal. Gameplay tables are compiled in from `assets/game` and `assets/world`; `config/world_content.json` holds hand-checked overrides.
- Machine-specific paths, binary anchors and local findings live in the gitignored `docs/LOCAL_NOTES.md` and `*.local.md` files.

## User preferences

- Never launch `TERA.exe` or `tera-launcher` from an agent session; the user starts the launcher from their desktop. Agents may start headless `tera-server` / `tera-portal`.
- No docs-only commits; handoff and session docs stay at or under 200 lines (same rule in the DarkBlood repo).
- Documentation in English. No binary addresses or decompiled names in tracked files.
- Owner `saitatter` pushes verified commits directly to `main`.

## Sorcerer Fireball, Backstep and quest conversations (2026-12-05)

- Desktop report: Fireball hit every enemy around the Sorcerer. Its only area is the projectile's flight range (radius 465, 360°, `MaxTargets` 1) and the server applied it around the caster, ignoring `MaxTargets`. Projectile skills now fly from the cast position toward the client's end point (or the named target), hit the first NPC within the projectile radius plus 30 units, and land after the launch delay plus flight time. The hit survives the caster's next skill. Every impact now honours its area's `MaxTargets` (8 when unset).
- Desktop report: Backstep teleported the Sorcerer. The client sends `C_START_SKILL` with a zero destination; the server then discarded the cast's position and heading and replayed the skill from its last known location. The cast position and heading are now kept. A follow-up desktop run showed the Backstep then playing in place: the historical server computes where a moving stage ends (caster plus root motion along the facing, terrain-adjusted) and sends it as the `S_ACTION_STAGE` destination, and the GF client moves toward that point. A moving skill cast without a destination now gets that end point (no terrain collision yet). Still in place on the desktop: for an unobstructed moving stage the historical server sends no anim sequence at all (explicit distances only when terrain cuts the path or the stage moves to a target), and our `-100 × 2` override froze the root motion. Such stages now send an empty `AnimSeq`.
- Desktop report: talking to Glennock for "Speak with Glennock" advanced the quest at once. NPC contact now opens the NPC menu (type 0) with one button per quest conversation; picking it credits the talk objective and plays the story (type 3), with the turn-in, manual branch options or Continue. Contact objectives without dialogue still count on contact. Inside the conversation the closing button uses the task's historical `완료버튼Text` label (59901 task 1 "Right. Okay.", task 3 "What can I do next?"), which GF keeps in `StrSheet_Quest` while stripping the tag from its quest data. `tera-codegen datasheets` writes the string IDs to `assets/game/quest/complete_buttons.tsv` (4,357 tasks) and the catalog resolves them into `CompleteButton` (4,188 tasks). The local catalog was regenerated (previous: `data/game_data.before-complete-buttons`); validation matches the previous catalog.
- Dialog buttons follow the historical types: NPC menu quest entries 27/14 (available, ordinary/mission), 37/16 (in progress), 20/13 (the task pays a reward here), repeatable +1 (not modelled); branch options and services 1; the conversation's completion button 5 (the GF bottom bar with the interaction key). Neither the menu nor the conversation has a Goodbye button. With the quest types the GF menu showed only Cancel: the historical server gives a quest entry the quest ID as its button ID, and the client drops quest-icon buttons without it. Quest entries now carry it; `C_DIALOG` accepts either the position or that ID (which one GF echoes is unverified).
- `59901` "To Help by Gathering": task 3 is a historical flag-item delivery (`찔러준아이템전달Task`): Tiaran's Bark Sample is a virtual item with journal icon 59901 and GF text `59901005`/`59901006`, never an inventory item. The historical server picks an NPC's quest marker from the current task: turn-in when the task pays a reward group, active otherwise (repeatable quests add one to the available and active values). Task 3 pays reward group 1, so Glennock gets the mission turn-in marker 2 (the user's red icon) as soon as the sample is gathered; the server sent active 11 before. Markers now follow that rule; the repeatable +1 variant is not implemented.
- Tests: a projectile hits the NPC on its aim line instead of a closer one beside it, after its flight time; a Backstep with a zero destination starts where the client stands and ends 200 units behind it; quest dialog tests pick the conversation from the menu. All workspace tests and Clippy passed.
- Desktop checks: restart the server, then Fireball into a group, Backstep, Glennock's menu at 59901 tasks 1 and 3, and his marker after gathering the sample.

## Empty achievement window (2026-12-05)

- Desktop report: the achievement window was empty. The GF client never sent `C_REQUEST_ACHIEVEMENT_LIST` in the traced session; the historical server pushes `S_LOAD_ACHIEVEMENT_LIST` from its on-spawn update instead (and from the explicit request). World entry now sends it after the crest list; the test login sequence expects it.
- Achievements still only complete through their quest (`check` template 4012). GF `AchievementList` has 2,743 achievements and 3,733 conditions over about 100 templates (count 1001 deaths, 1002 quests, 1009 kills, 1010 bosses, 1011 dungeon bosses, check 4002 level, 4003 money, 4023 other achievements, exploration, crafting, PvP, events). Progress, `S_UPDATE_ACHIEVEMENT_PROGRESS`, `S_ACCOMPLISH_ACHIEVEMENT` and rewards are the proposed next slice.

## Test layout and C# doc cleanup (2026-12-05)

- Server tests: `tests/combat.rs` (1,857 lines) became `skills`, `npc_ai`, `world_content`, `services` and a smaller `combat`; quest tests moved from `world_interactions` to `quest_world`. The shared helpers `rules`, `ping` and `move_to` live in `tests.rs`, and `TestClient::receive_next` (skip frames until a packet type arrives, 3 s deadline) replaces the two free-function copies.
- `STATUS.md` lost its C#-era verification logs (in git history); `ARCHITECTURE.md` and `STATUS.md` mention C# only as the retired implementation.

## Module splits: combat, dialog, Visit and RuntimeCatalog (2026-12-05)

- `combat.rs` (2,011 lines) is now `combat/`: `mod.rs` (state, tick, request dispatch), `skills.rs` (presses, connections, lock-on, cancel, the cast), `hits.rs` (hit resolution, boss gauge), `loot.rs` (pickup, kill rewards, kill objectives), `revive.rs`.
- `dialog.rs` is `dialog/`: `mod.rs` (the dialog protocol and choices), `world_npcs.rs` (nearby NPCs and markers), `quest_flow.rs` (accept, complete, final rewards, contact objectives).
- `world.rs` is `world/`: `Visit` keeps its struct, selection, load and packet handling in `mod.rs`; its methods moved to `stats`, `abnormalities`, `presence`, `movement` and `settings`.
- `datacenter` `cache.rs` is `cache/`: `load`, `world_content`, `journal` (quest and task rules), `quests`, `skills`, `services`.
- Moves only, no behaviour change: same 116 tests, Clippy clean.

## Logging, mutexes and local data cleanup (2026-12-05)

- Server logging uses `tracing`. `TERA_LOG` takes a filter (default `info`); per-hit NPC combat (`combat`), spawn sends (`npc`) and view-range changes (`world`) are now `debug` and silent by default. Output goes to stderr without colours when not a terminal, so `data/rust_server.log` stays plain.
- The server's shared state (`Database`, `Players`, `Parties`, `WorldNpcs`, reports) uses `parking_lot::Mutex`: a panic while holding a lock no longer poisons it and takes the server down; the 59 `lock().unwrap()` calls are gone. `tera-profile` keeps std locks.
- Local `data/` cleanup with the owner's consent: 62 GB to 26 GB. Kept `client-dump`, `extracted-115`, `game_data`, `game_data.before-skill-connections`, `tera.db`, configs, logs, research folders and `world_content.local.json.before-tables`. Smoke directories cited in local notes are gone; their results remain in the notes. `skilldata-sheet` (SkillData as XML) can be regenerated with `extract --sheet SkillData`.

## Session loop and journal reads (2026-12-05)

- Audit item 2. The session loop repeated "sync world NPCs, mirror visible NPCs" after five timers and "refresh markers, sync quest collections, sync NPCs" after work-object ticks. One `after_world_change` helper in `session/dispatch.rs` now does it for every timer and work event, with a `Change::Npcs` / `Change::Quests` choice.
- `quests::load_journal` is the shared journal read; `quests::sync_world` resends markers, quest collections and nearby NPCs from one read. `gathering::sync_quest_collections` and `dialog::sync_world_npcs_with` take the journal from the caller. World entry (`C_LOAD_TOPO_FIN`) reads the journal once for collections, quest actors and NPCs instead of three times; the work-object sync no longer re-reads it when no teleport advanced it. Reads inside read-modify-write closures stay where they are.
- All workspace tests and Clippy passed. Desktop check: quest markers, quest collection nodes and nearby NPCs after gathering, crafting, work objects and encounter spawns.
- The full previous handoff (932 lines) was moved to the local archive; this file was rewritten to the 200-line limit.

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

## Next targets

1. Remaining audit items in `docs/PROJECT_AUDIT.md`: catalog fixture builder for tests, hard-coded content IDs, a database connection pool for more than LAN use.
2. Desktop checks listed in the sessions above (Stepstone 59905–59912, combo resets, hit timing, level-70 skill window).
3. New quest task kinds for the 278 quests still missing them (condition, branch, PC move, escort, dungeon event, Dark Rift).
