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

## Review fixes: loot, achievement rewards, zone saves, peer despawns (2026-12-05)

- A loot pickup into a full bag removed the drop from the registry and lost it. A failed grant now puts the drop back and tells the player the bag is full; the combat test fills the bag, fails, frees it and loots the same drop.
- Achievements were stored as done before their rewards, each reward in its own transaction, so a full bag lost items. Completion, money and items now commit together; what does not fit goes out as an `Achievements` parcel (database test).
- Location saves never wrote the zone: Teleport to Village, quest teleports into another zone and the logout save paired the old zone with new coordinates. `save_location` and `save_world_state` now always store the zone (the GM teleport uses the same call); the services test starts in zone 13 and checks zone 5 after the village teleport.
- Peer replication dropped a `S_DESPAWN_USER`/companion despawn when the viewer's mailbox was full while forgetting the avatar, leaving a ghost. Such despawns are queued per viewer and retried before the next spawn and on the viewer's reconcile (unit test).
- World content: the compiled tables now load first and `config/world_content.json` last, so hand-checked corrections win on shared keys (every section replaces per key; placements and encounter spawns merge). No current correction conflicts with the tables. Startup logs the sources.
- `tera-portal` accepts `TERA_PORT` like the server (`TERA_GAME_PORT` still wins). `AGENTS.md` known gaps and the architecture's catalog format note were stale and were updated.
- Not done: party achievements still come from roster packets (only a dropped roster loses them); SQLite contention needs measuring before any pool; typed test fixtures and the `npcs.rs`/`dialog` splits are refactors left for later. The server ignores `TERA_DATACENTER_PATH` (the launcher sets it); it loads only the prebuilt catalog, which matters for releases.

## NPC menu type, quest offers, starter items and adventure coins (2026-12-05)

- Desktop report: Glennock's menu showed only Cancel. The GF `S_DIALOG` handler opens the NPC menu window (the only one listing quest entries) for dialog type 1 alone; type 0 opened the conversation window, which ignores quest buttons. The menu now uses type 1 (confirmed on the desktop).
- Quest offers (type 2) carry one `Accept` bar with the interaction key (button type 5), without Goodbye or the quest title, as in GF footage; closing the window declines.
- After a turn-in the conversation stays open on the NPC's next quest offer when there is one, instead of closing (GF footage: 59902 follows 59901 without a new contact). The quest dialog test now covers it with a follow-up offer.
- Starter items follow the historical creation data: 20 minor HP (6550) and 20 minor MP (6560) potions; Reapers get 6551/6561 ×20, 362 ×10, 391 ×3 and 200999 ×5. Before: 10 × 6550 and 10 × 6552. Existing characters keep their bags; only new characters get the new set.
- Adventure coins: maximum 1,400 (GF footage at level 1) instead of 1,000. The historical servers have no adventure coin system (their "fatigability" is the production points, `FatigueConfig` max 4,000), so the regeneration rate is unknown; nothing spends coins yet, so they stay full.

## Sorcerer Fireball, Backstep and quest conversations (2026-12-05)

- Desktop report: Fireball hit every enemy around the Sorcerer. Its only area is the projectile's flight range (radius 465, 360°, `MaxTargets` 1) and the server applied it around the caster, ignoring `MaxTargets`. Projectile skills now fly from the cast position toward the client's end point (or the named target), hit the first NPC within the projectile radius plus 30 units, and land after the launch delay plus flight time. The hit survives the caster's next skill. Every impact now honours its area's `MaxTargets` (8 when unset).
- Desktop report: Backstep teleported the Sorcerer. The client sends `C_START_SKILL` with a zero destination; the server then discarded the cast's position and heading and replayed the skill from its last known location. The cast position and heading are now kept. A follow-up desktop run showed the Backstep then playing in place: the historical server computes where a moving stage ends (caster plus root motion along the facing, terrain-adjusted) and sends it as the `S_ACTION_STAGE` destination, and the GF client moves toward that point. A moving skill cast without a destination now gets that end point (no terrain collision yet). Still in place on the desktop: for an unobstructed moving stage the historical server sends no anim sequence at all (explicit distances only when terrain cuts the path or the stage moves to a target), and our `-100 × 2` override froze the root motion. Such stages now send an empty `AnimSeq`.
- Desktop report: talking to Glennock for "Speak with Glennock" advanced the quest at once. NPC contact now opens the NPC menu (type 1) with one button per quest conversation; picking it credits the talk objective and plays the story (type 3), with the turn-in, manual branch options or Continue. Contact objectives without dialogue still count on contact. Inside the conversation the closing button uses the task's historical `완료버튼Text` label (59901 task 1 "Right. Okay.", task 3 "What can I do next?"), which GF keeps in `StrSheet_Quest` while stripping the tag from its quest data. `tera-codegen datasheets` writes the string IDs to `assets/game/quest/complete_buttons.tsv` (4,357 tasks) and the catalog resolves them into `CompleteButton` (4,188 tasks). The local catalog was regenerated (previous: `data/game_data.before-complete-buttons`); validation matches the previous catalog.
- Dialog buttons follow the historical types: NPC menu quest entries 27/14 (available, ordinary/mission), 37/16 (in progress), 20/13 (the task pays a reward here), repeatable +1 (not modelled); branch options and services 1; the conversation's completion button 5 (the GF bottom bar with the interaction key). Neither the menu nor the conversation has a Goodbye button. With the quest types the GF menu showed only Cancel. Giving quest entries the quest ID as button ID (historical behaviour, kept) did not help: the packet trace showed the entry arrive intact. The GF `S_DIALOG` handler opens its NPC menu window (which lists quest entries by button type 8–48, dialog buttons 1–3 and menu buttons 51–64) only for dialog type 1; every other type opens the conversation window, which ignores quest buttons. The menu now goes out as type 1 instead of 0. The menu returns the button position; `C_DIALOG` also accepts the quest ID.
- `59901` "To Help by Gathering": task 3 is a historical flag-item delivery (`찔러준아이템전달Task`): Tiaran's Bark Sample is a virtual item with journal icon 59901 and GF text `59901005`/`59901006`, never an inventory item. The historical server picks an NPC's quest marker from the current task: turn-in when the task pays a reward group, active otherwise (repeatable quests add one to the available and active values). Task 3 pays reward group 1, so Glennock gets the mission turn-in marker 2 (the user's red icon) as soon as the sample is gathered; the server sent active 11 before. Markers now follow that rule; the repeatable +1 variant is not implemented.
- Tests: a projectile hits the NPC on its aim line instead of a closer one beside it, after its flight time; a Backstep with a zero destination starts where the client stands and ends 200 units behind it; quest dialog tests pick the conversation from the menu. All workspace tests and Clippy passed.
- Desktop checks: restart the server, then Fireball into a group, Backstep, Glennock's menu at 59901 tasks 1 and 3, and his marker after gathering the sample.

## Achievements: window, progress and rewards (2026-12-05)

- Desktop report: the achievement window was empty. The GF client never sent `C_REQUEST_ACHIEVEMENT_LIST`; the historical server pushes `S_LOAD_ACHIEVEMENT_LIST` from its on-spawn update. World entry now sends it after the crest list (the test login expects it).
- The catalog keeps every `AchievementList` condition (`Count` event or state check, `Template`, `Value`), `Active`, `Points`, `Money` and the `ItemReward` items the old extractor missed (772 achievements). Local catalog regenerated (previous: `data/game_data.before-achievements`); validation unchanged.
- `achievements.rs`: per-character event counters keyed by template and `value1` (`character_achievement_events`): deaths 1001 (at revive), quests 1002, money earned 1003 (gold loot, quest money, merchant sales), parties made/joined 1005/1006 (first party roster in the inbox), monster/boss kills 1009/1010, looted items 1018, successful enchants 1025, abnormality received 1074 (per abnormality), item used 1075 (per item). State checks: joined a party 1077, level 4002, money held 4003, quest 4012/4037, friends 4020, best enchant level 4021, other achievements 4023, item bought 4030, abnormality suffered 4032. Conditions keep `Param` (`value1`) and `Value` (`max`, else `value1`). Hooks queue events on the visit; the session counts them after each request, work event, inbox message and combat tick. Accomplishing stores the time, pays items and money, re-sends the list with laurel points and posts a chat notice.
- Packets from the historical server writers (TW opcodes 0x884c, 0xb528, 0x6f88, 0x5a0f): `S_UPDATE_ACHIEVEMENT_PROGRESS` = array of `{array requirements {int32 condition id, int32 type 1 count/2 check, int64 count or 1}, int32 id}`, sent for open achievements whose counters an event moved, and at world entry for started counters and partly met multi-condition achievements; `S_ACCOMPLISH_ACHIEVEMENT` = array of `{int32 id, uint64 time, bool new}`, int32 season (-1), int32 grade, sent with the list after accomplishing (the chat notice is gone); `C_APPLY_TITLE {int32}` and `S_APPLY_TITLE {uint64 game id, int32 title, int64 title count}`. Titles are keyed by their achievement (`TitleReward@title` is `@Achievement:<id>501`, 860 achievements); the applied title is stored (`character_titles`) and sent in the list. `progression/achievement_any_condition.tsv` restores the 24 TW `conditionCheckMethod="OR"` achievements. GF 115.02 layouts are unverified on the desktop.
- Open: ability rewards, titles on `S_SPAWN_USER` for peers, and the templates whose systems or parameters are missing (exploration sections, crafting levels, dungeon clears and bosses, PvP, battlegrounds, fishing, Pegasus, events); the TW datasheets still carry many of the parameters GF strips.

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
