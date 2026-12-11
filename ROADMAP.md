# Roadmap

Development milestones for **tera-server-emulator** targeting **TERA Online PC (Gameforge EU `115.02` x64)**.

## Rust migration

- [ ] Verify on the desktop that Argon Predator (`828:5000`) appears before dealing damage after relogging during quest `59906`, task 5.

- [x] Consolidate quest inventory effects, group HTTP handlers, extract session transport and remove NPC-count gating from starter inventory. See the [server module layout](docs/ARCHITECTURE.md#server-module-layout).

- [x] Extract online player state, shared progression rules, SQLite parcel persistence and GPUI views. [Verification and desktop follow-up](docs/SESSION_HANDOFF.md#rust-modularity-implementation-2026-12-02).

- [x] Compile the GF opcode registry and typed codecs from the shared schemas, verify against the C# encoders, port SHA-0 and Pike, and exercise encrypted arbiter login.
- [x] Centralize Rust incoming route declarations in a compile-checked opcode, packet-type, and handler-group registry. Use official `rustfmt` and remove the custom spacing tool.
- [x] Generate Rust request-route coverage against the C# baseline for the README, opcode registry, and GitHub Actions summary. [Protocol coverage](README.md#status)
- [x] Replace the C# progress generator with `cargo run -p tera-codegen -- progress`. It reports per-system opcode coverage against all GF opcodes and unknown fields per implemented packet, and CI checks it with `--check`.
- [x] Port the playtime, simple-tip, right-item list, event guide and flying-location requests to Rust. Remove the C# `Tera.Portal`, which the Rust portal replaces.
- [x] Port the achievement list, skill learn list, quest sharing and the empty native store catalog. Register appearance, guide, village-info and projectile-hit requests as explicitly ignored.
- [x] Remove the C# solution, tests, tools and benchmarks. CI runs only the Rust workspace and the protocol progress check.
- [ ] Port the encrypted combat-deadline benchmark client to Rust; the C# client was removed with the solution.
- [x] Replace the dispatch `if` chain with ordered routes and drive class resources from `combat/stamina.tsv`.
- [ ] Replace the remaining per-ID special cases following the [generalization plan](docs/GENERALIZATION.md).
- [x] Drive level experience display, combat stance timeout, loot ownership and range, HP regeneration, revival HP and the default NPC return distance from `constants.tsv`.
- [ ] Reconstruct the class `ManaPoint` rules (MP gain, decay and regeneration) and add a curated NPC walk and run speed table. [Hardcoded value audit](docs/GENERALIZATION.md#hardcoded-value-audit-2026-12-03)
- [x] Index online players by world space for NPC perception and profile `NpcRegistry::tick` with the reusable [profiler](docs/PROFILING.md). [Storage benchmark](docs/SIMULATION_RESEARCH.md#npc-storage-layout-and-the-ecs-question)
- [x] Deliver quest share offers to party members in the same world space and handle acceptance and decline through chat.
- [ ] Verify the GF `115.02` native quest share prompt and cancel layouts, then wire the desktop dialog.
- [x] Read the encrypted GF DataCenter, enumerate its sheets, and serve the standalone portal API.
- [x] Create and list a character against SQLite through the encrypted Rust server.
- [x] Port the basic world session through character selection, topology acknowledgement, spawn, movement persistence, and return to lobby.
- [x] Port client settings, visited sections, the local HTTP status endpoint, GPUI file selection and server lifecycle controls.
- [ ] Verify desktop IPC and the rest of the world bootstrap. Catalog extraction and local gameplay overlay parity are pending.
- [x] Port peer visibility and movement, local and global chat, whispers, friend and block lists, and basic party rosters.
- [ ] Verify desktop rendering, catalog-backed instance scopes and combat-driven party updates.
- [x] Port inventory listing, sorting, item movement, equipment changes, tooltips, and whole-stack warehouse transfers.
- [x] Port saved quest journal, mission completion display, persistent per-character quest tracker visibility, abandonment, and skill grants.
- [x] Extract equipment metadata and class skill grants from the raw local DataCenter when the cache lacks them.
- [x] Verify atomic inventory and currency services, gathering cooldown persistence, companion registration persistence, catalog-driven potion effects, and configurable merchant settlement.
- [x] Wire configured companion registration to inventory item use and verify exact-stack consumption.
- [x] Verify transactional quest acceptance, objective credit, progression and completion in storage tests, and configured enchanting through the encrypted server.
- [x] Wire configured gathering routes, companion summoning and merchant opening through NPC dialogue.
- [x] Wire quest acceptance by territory and reach objectives with transactional item effects and configured automatic completion.
- [x] Port NPC quest dialogue and turn-in, quest marker reconciliation, work objects, movies, quest teleports, combat, NPC simulation, kill quests, loot drops, player death/revive, skill learning, mounts, abnormalities, and vitals regeneration.
- [x] Port glyphs/crests, native mail/parcel UI, unstuck, local `/shop` HTTP UI & `/api/gm/command` bridge, GPUI launcher multiboxing/GM console/log viewer, and DataCenter UTF-16LE string patcher CLI (`find-string`, `patch-datacenter`, `restore-datacenter`).
- [x] Extract the game-independent launcher kit (`emu-launcher-core`, `emu-launcher-ui`) with themes, editable text inputs, latency probes and a changelog with commit badges.
- [x] Add the server options page, the GM command catalog with parameters, macros and pins, and move the kit to the separate `emu-launcher` repository pinned by tag.
- [ ] Add a release updater to `tera-launcher` (the DarkBlood launcher has one) and confirm the new pages on the desktop.
- [x] Catalogue the historical server's 548 GM console commands in 23 categories (`assets/gm`), run GM commands inside the target session from chat and the launcher bridge, and report coverage in the progress block. 47 of 513 in-scope commands are implemented.
- [ ] Implement the remaining GM commands by category, starting with NPC spawning, items and inventory, and the tutorial quest skip (`C_JUMP_QUEST`).
- [x] Import historical movie, teleport and item-use tasks for every quest GF ships them empty (148 tasks in 96 quests).
- [ ] Add task kinds for the other stripped historical tasks: condition, branch, PC move, escort, dungeon event and Dark Rift (278 quests).
- [ ] Verify IPC, GPUI launcher, and full world gameplay on the Windows desktop with unmodified `TERA.exe` before retiring the .NET entry points.

## Gameplay Fidelity v3

- [x] Add Rust `inspect --input` and full or selective `extract`. Preserve the ordered tree, duplicate occurrences, raw records and the full unpacked image. Generate structural inventory reports. [Extraction format](docs/ARCHITECTURE.md#datacenter-extraction)
- [x] Remove the 24-entry cap from cached template skill grants.
- [x] Generate Rust runtime item metadata and class skill grants from a full extraction. Verify deterministic output and compare the tables with the GF revision 387463 cache. [Runtime catalog generation](docs/ARCHITECTURE.md#runtime-catalog-generation)
- [x] Generate player skill definitions, NPC attacks and the template skill index in Rust. Preserve eligible NPC attacks beyond the former eight-entry limit.
- [x] Generate NPC templates, standard spawn tables and ambient placements in Rust. Verify localization, quest phase fields, coordinates, headings and patrol points against the GF cache.
- [x] Generate quests, work objects, quest collections and teleport records in Rust and list unsupported quest tasks. Verify parity against the GF cache and exercise the opening quest from the generated catalog over encrypted loopback.
- [x] Generate equipment statistics and shop tables in Rust. Compare all fields against the GF cache and verify the Rust shop endpoint.
- [x] Generate the remaining world and service tables in Rust. Verify all 13 against the GF cache and start the Rust server directly from the generated catalog.
- [x] Compare the configured Stepstone work effects, teleports, NPC phases and perception profiles with the raw GF client DataCenter. Record which fields the client supplies. [Stepstone source audit](docs/PROTOCOL.md#stepstone-world-content-source-audit)
- [x] Measure the Rust Stepstone doll script and topology packet interval over encrypted loopback.
- [ ] Measure Stepstone departure-script playback and the interval to topology load on the GF desktop client.
- [x] Port the optional world-content overlay importer and verify its generated configuration against the .NET tool.
- [x] Execute imported weighted work-object outcomes in Rust for NPC spawns and timed area abnormalities.
- [x] Validate catalog compatibility, hashes and record integrity in Rust. Audit the full extraction and report unresolved catalog references.
- [x] Generate coverage reports for quest interpretation and missing skill references, compare extracted sheet contents across revisions, and exercise the CLI pipeline with synthetic DataCenter images in CI.
- [x] Record runtime fallback usage for player skills, NPC attacks and quest travel. Verify the Stepstone doll teleport over encrypted loopback.
- [x] Benchmark full DataCenter extraction, catalog generation and catalog loading on GF revision `387463`.
- [x] Report native field availability and catalog population for NPC phases, work-object effects and teleport payloads.
- [x] Extend field-level coverage to quest event payloads, player skill timing and projectile fields, and NPC attack timing and range.
- [x] Project movement task territory references supported by the native client geography and report unresolved territories.
- [x] Resolve movement tracker conflicts with authored channeling membership or a corroborated Pegasus arrival. Verify quest `59911` task 5 on arrival in Velika.
- [ ] Resolve remaining movement tracker conflicts, missing territories, absolute-height fences and timed objectives using version-specific evidence.
- [x] Export full and selective lossless XML, load checksummed compact binary catalogs, run bounded parallel projection, and reuse verified builds and unchanged packed tables.
- [x] Classify unresolved references by source availability. Resolve unambiguous work-object task scopes and derive NPC attack range from authored hit areas when available. Record remaining NPC attack range and timing fallbacks at runtime.
- [ ] Resolve remaining source and projection gaps as evidence becomes available, including shared work-object scopes, out-of-range player skill templates and unavailable combat parameters.
- [x] Inventory the local GF client artifact families and map the Rust scheduling baseline. Define evidence scopes and the timing fixtures for comparing simulation designs. [Simulation research](docs/SIMULATION_RESEARCH.md)
- [x] Measure combat deadline dispatch and effect application in the production Rust executable across 1, 8 and 32 private instances using a repeatable encrypted fixture. [Combat timing](docs/SIMULATION_RESEARCH.md#combat-deadlines-and-private-instances)
- [x] Prototype independently scheduled NPC impacts and compare them against tick-based impacts on the same encrypted combat fixture. [NPC impact prototype](docs/SIMULATION_RESEARCH.md#npc-impact-deadline-prototype)
- [ ] Measure GF desktop presentation and denser production workloads. Compare simulation ownership and entity storage on equivalent workloads and record the architecture decision. [Architecture gate](docs/SIMULATION_RESEARCH.md#timing-fixtures-for-the-architecture-decision)
- [x] Add a pure damage engine with deterministic rolls: critical chance from direction, critical factor and resist and level gap; basic power from the weapon roll, hit power and attack stat; critical and combined power; defence with ignore-defence. Import skill `totalAtk`, damage type, per-area `Effect@atk` and NPC attack, defence and size from GF (catalog format 8). Ship class base stats as `assets/game/combat/class_stats.tsv`. Keep the previous estimate behind an `EstimatedDamage` fallback.
- [x] Resolve connected skills from category, abnormality, change and `connectNextSkill` rules, restoring the category lists GF strips in `assets/game/combat/skill_connections.tsv`. [Protocol](docs/PROTOCOL.md#skill-connections-and-combo-chains-2026-12-04)
- [ ] Verify class combo chains on the desktop client, starting with the Warrior Scythe and the Brawler Quick Dash follow-ups.
- [ ] Verify damage and critical hits on the desktop client. The engine computes 26 (52 critical) for a level 3 Warrior's first combo hit on Varkas and 49 for Varkas's basic attack on that Warrior. Direction quadrants, rounding and per-NPC critical stats remain estimates.
- [ ] Ship the remaining curated gameplay tables the client DataCenter strips in `assets/game` and use them in progression, NPC and combat rules.

## Phase 1 — Transport, Crypto & Launcher *(Complete)*
- [x] .NET 9 solution scaffold under AGPL-3.0 (`Tera.Crypto`, `Tera.Protocol`, `Tera.Server`, `Tera.Portal`, `Tera.Launcher`)
- [x] Clean-room SHA-0 + Bluehole/Pike stream cipher (`Tera.Crypto`) verified against FIPS 180 and Pike keystream vectors
- [x] Native Avalonia UI desktop launcher (`Tera.Launcher`) using `WM_COPYDATA` IPC (`LAUNCHER_CLASS`), Protobuf `ServerList`, release changelog, GM Console, and 1–4 client multiboxing
- [x] Unmodified `TERA.exe` (GF `115.02`) displays `TeraEmu-115.02` in Server Select and completes TCP + 4×128-byte key exchange
- [x] Live `C_CHECK_VERSION` → `S_CHECK_VERSION` and `C_LOGIN_ARBITER` → `S_LOGIN_ARBITER` verified
- [x] Honor custom runtime catalog paths in managed server startup and serialize default catalog builds with rollback on failed replacement.
- [ ] Verify custom catalog startup and setup error feedback in the Windows desktop launcher.

## Phase 2 — Character Lobby & Persistence *(Complete)*
- [x] Full `S_GET_USER_LIST` serialization for GF `115.02`
- [x] Character name check, creation (`C_CAN_CREATE_USER`, `C_CREATE_USER`), lobby slot ordering, and deletion
- [x] SQLite persistence (`Tera.Database`) for characters, progression (level/XP/HP/MP/gold), inventory, quests, and friends
- [x] Character selection (`C_SELECT_USER` → `S_SELECT_USER`)

## Phase 3 — World Entry & Movement *(Complete)*
- [x] `DataCenter_Final_EUR.dat` reader & TSV cache (`Tera.DataCenter`) for skills, NPC templates, world spawns, and quests
- [x] World login sequence (`S_LOGIN`, `S_LOAD_TOPO`, `C_LOAD_TOPO_FIN`, `S_SPAWN_ME`)
- [x] Player movement (`C_PLAYER_LOCATION` / `S_USER_LOCATION`) and multi-client visibility (`S_SPAWN_USER`, `S_DESPAWN_USER`)
- [x] Chat (`C_CHAT` / `S_CHAT`, `C_WHISPER` / `S_WHISPER`) and unified GM commands (`!` chat + localhost GM Bridge)

## Phase 4 — Gameplay Systems *(Implemented; Live Verification In Progress)*
- [x] NPCs, monsters, official DataCenter spawning, aggro retaliation, death (`S_DESPAWN_NPC`), and 15s respawn
- [x] Action combat (`C_START_SKILL`, `C_START_INSTANCE_SKILL`, `C_START_COMBO_INSTANT_SKILL`, `C_START_TARGETED_SKILL`, `C_PRESS_SKILL`, `C_NOTIMELINE_SKILL`, `S_ACTION_STAGE`, `S_ACTION_END`, `S_EACH_SKILL_RESULT`, `S_CREATURE_CHANGE_HP`, `S_BOSS_GAGE_INFO`), XP (`S_PLAYER_CHANGE_EXP`), and level-up (`S_USER_LEVELUP`)
- [x] Persistent inventory & equipment (`S_ITEMLIST`, `C_USE_ITEM`, `C_UNEQUIP_ITEM`, `C_MOVE_ITEM`, `C_DEL_ITEM`), consumables, and monster loot drops (`S_SPAWN_DROPITEM`, `S_DESPAWN_DROPITEM`, `C_TRY_LOOT_DROPITEM`)
- [x] Quests (`C_NPC_CONTACT`, `S_DIALOG`, `C_DIALOG`, `S_QUEST_INFO`, `C_CANCEL_QUEST`, `C_COMPLETE_QUEST`), kill-objective tracking, and XP/gold rewards
- [x] Social systems: emotes (`C_SOCIAL`/`S_SOCIAL`), whispers (`C_WHISPER`/`S_WHISPER`), party management (`S_PARTY_MEMBER_LIST`, `C_LEAVE_PARTY`, `C_DISMISS_PARTY`, `C_BAN_PARTY_MEMBER`, `!party`), and persistent friend lists (`C_ADD_FRIEND`, `C_DELETE_FRIEND`, `S_FRIEND_LIST`)
- [x] Encrypted loopback verification of character reservation, topology reload, lobby return, party cleanup, combat damage, contested loot, and persisted quest rewards
- [ ] Live multi-client verification of world reload and lobby return, combat damage, loot drops, quest turn-ins, `S_SPAWN_USER`, and parties in unmodified `TERA.exe`
- [ ] Resolve the original client layouts and timings for the gameplay flows that differ from the headless tests

## Phase 5 — Progression, NPC Simulation, and Client Compatibility

- [x] Track catalog-defined kill targets, kill groups, and single-NPC visits, with per-objective counters, forward task links, and catalog-driven markers
- [x] Exercise an NPC visit, work-object interaction, and quest-sample delivery through encrypted loopback with the local DataCenter
- [x] Send per-objective counters, use DataCenter titles in dialog buttons, and enforce the single prerequisite in the opening quest chain
- [x] Complete the bark delivery and accept the follow-up in the GF `115.02` desktop client
- [x] Complete Sticky Grass collection, the Zo-Zo recipe, item delivery, and the move to zone 9827 in GF `115.02`
- [x] Verify the native Needle and Thread progress bar and Tiaran Sapling arrow from GF desktop checkpoints
- [x] Confirm remaining Sticky Grass markers clear in the GF desktop client after the server refreshes the collection actors
- [x] Send localized NPC and quest dialogue keys, and persist the original client's bag drag and pocket sort
- [x] Resolve the solo kills and village territory objectives in the next two Stepstone Isle missions
- [x] Enforce all authored quest completion prerequisites and verify direct use of an owned quest document against the native GF catalog
- [x] Support automatic and manual quest branches with persisted endings, counted gather deliveries, repeat hunts and item/skill conditions.
- [ ] Verify branch choices, repeat turn-ins, counted gathers and condition feedback in the GF desktop client. Resolve missing quest data, territory-triggered acceptance, timed expiry and reset.
- [x] Verify straight-line NPC chase, retaliation, death, respawn, and area-of-interest visibility with two encrypted loopback clients
- [x] Follow native ambient patrol coordinates and support configured attack priorities and health-based priority switches
- [ ] Verify NPC movement packets in the official client and establish navigation, collision, and scripted encounter behavior
- [ ] Map native per-skill conditions and encounter phase actions
- [x] Verify player death and local revive, plus persisted equip/unequip and inventory refresh, through encrypted loopback
- [x] Route revive cancellation to the ordinary death panel and verify a later normal revive in the encrypted fixture.
- [x] Trace both GF reaction position reports and verify their layouts. Serve catalogued buff tooltip values for active effects through the encrypted server.
- [ ] Issue authoritative grounded and air reactions and validate their position reports. Verify reaction movement, tooltip rendering and the death panel on the GF desktop.
- [ ] Implement dismantling, warehouse slot operations, pocket expansion, presets, binding, combining and repair.
- [ ] Confirm death, revive, and applied equipment in the official client. Exercise a persistent solo and LAN gameplay loop
- [x] Separate routed packets, ignored requests, schema-only entries, and mapped-only entries. Record the first gaps in progression, item, and social flows in [Protocol](docs/PROTOCOL.md#7-progression-item-and-social-evidence)
- [x] Enforce individual skill cooldowns and charges from GF DataCenter and verify cast rejection and recharge through encrypted loopback
- [x] Send per-NPC quest markers on spawn and refresh them when quest progress changes
- [x] Handle DataCenter skill redirects and MP consumption, apply immediate dodge invulnerability, and use the mission marker values
- [x] Filter quest-phased tutorial NPCs (`827:100`/`105` Anya and `827:222`/`242`/`223` Edmund White) per session so overlapping variants despawn cleanly on quest transitions
- [x] Stop resending `S_START_COOLTIME_SKILL` on rejected recasts so client cooldown sweep bars do not reset on spam clicks
- [x] Verify ordered peer rebuilds, packed cooldown IDs, passive critter damage, completed mission history, and the saved toy delivery through encrypted loopback
- [x] Verify corrected peer and party wire offsets, multi-quest abandonment, Zo-Zo task phasing, padded skill requests, and private loot through encrypted loopback
- [ ] Retest peer rendering in both desktop clients, the party panel, cooldown sweeps, passive labels, Zo-Zo, critter ground height, completed story journal entries, and the saved toy delivery
- [ ] Capture the GF Add to Quest Tracker toggle and verify tracker persistence after quest updates and reconnect
- [x] Extract GF `115.02` `SkillData` stage durations and NPC attack skill IDs (Patch 74+ 64-bit `skillid` bit 32 NPC flag), play multi-stage player actions, broadcast mob attack animations, add out-of-combat HP / continuous MP regeneration, and remove invalid legacy starter item `600`
- [x] Replace the fixed `380`-unit 360° melee combat hitbox with DataCenter `SkillData` `<Targeting>` / `<AreaList>` ranges, cones, hit timing delays, and `C_NOTIFY_LOCATION_IN_ACTION` mid-skill position updates
- [x] Replace placeholder monster XP (`level * 120`) and linear level curve (`level * 500`) with `NpcData` XP / `level * 35` fallback, progressive level thresholds (`500 * level^2.2`), and level-difference scaling
- [x] Persist player world coordinates periodically during movement and flush all online sessions on server shutdown so reconnects and restarts resume at the exact last location
- [x] Persist client hotbar/UI settings (`C_SAVE_CLIENT_USER_SETTING` / `S_LOAD_CLIENT_USER_SETTING` / `C_SAVE_CLIENT_ACCOUNT_SETTING` / `S_LOAD_CLIENT_ACCOUNT_SETTING`), emit `S_START_COOLTIME_ITEM` & `S_CREATURE_CHANGE_HP` on consumables, learn Riding Skill books (`character_learned_skills` -> `S_SKILL_LIST` Ride tab + `C_START_SKILL` mount toggle), and handle `C_SHOW_ITEM_TOOLTIP_EX` requests
- [x] Improve combat feedback & VFX: emit `S_EACH_SKILL_RESULT` on monster-to-player hits (damage numbers, hit flash, flinch), synchronize player hit results to `<Targeting time="...">`, send `S_USER_STATUS` combat stance, and seed/equip starter class weapons & armor (`CreateCharData` IDs)
- [x] Sync monster attack telegraph durations and impact timing to `NpcSkillData` `<StageList>` and `<Targeting time="...">` with dodgeable impact windows instead of applying instant damage at `t = 0` and ending `S_ACTION_END` after a fixed `850 ms`
- [x] Extract and implement GF `115.02` `S_SHOW_ITEM_TOOLTIP.18` in `schemas/inventory.prot` so inventory/equipment hover tooltips (`C_SHOW_ITEM_TOOLTIP_EX`) render item details
- [x] Apply equipped weapon/armor stat bonuses (`BonusAttack`, `BonusDefense`) to `S_PLAYER_STAT_UPDATE` and combat damage, populate `S_SKILL_LEARN_LIST` + `C_SKILL_LEARN_REQUEST`/`S_SKILL_LEARN_RESULT`, and wire native party invitation contracts (`C_REQUEST_CONTRACT` type 4 -> `C_ACCEPT_CONTRACT`/`C_REJECT_CONTRACT`)
- [x] Apply Rust gear attack and defense, timed Power and Endurance, passive HUD movement speed, and eligible cooldown and MP glyphs
- [x] Apply the Castanic Skirmish Running buff, enforce Warrior Evasive Roll RE cost, and run the Needle and Thread recipe timer
- [ ] Verify the Stepstone NPC and work-object icons, patrols, recipe bar, RE display, and Varkas HP bar in the desktop client
- [x] Show party members' buffs, absorb NPC damage with shield abnormalities and highlight changed bag slots after loot
- [x] Block frontal NPC attacks while a GF defence skill is held and broadcast `S_DEFEND_SUCCESS`
- [ ] Drain stamina while blocking, honour unblockable NPC attacks and gate block follow-ups (`afterDefenceSuccess`)
- [ ] Model Valkyrie runemarks (`S_WEAK_POINT`)
- [x] Send native `S_SYSTEM_MESSAGE` notices by `SMT_*` name and the `S_CREST_MESSAGE` cooldown reset banner
- [x] Report gameplay coverage weighted by authored usage (abnormality and passivity effects, quest task kinds) in the generated progress tables
- [x] Drop monster loot from the historical per-template bags, apply `IMMEDIATE` motes on pickup and tick periodic HP/MP abnormalities on players
- [ ] Validate damage formulas, effect stacking, conditional passivities, and additional glyph and abnormality types against GF evidence
- [x] Send learned active and passive skills through `S_SKILL_LIST.2`, and auto-dismount on combat cast or mob hit
- [ ] Live-verify inventory tooltips, hotbar item usage, learned Ride mount tab, starter weapon VFX, combat hitboxes, mob telegraphs, and native party invites in the GF `115.02` desktop client
- [ ] Verify skill learning prerequisites, class resources and effects, item eligibility and applied stats, and native party invitation transitions
- [ ] Retest dialog rendering, overhead markers, inventory capacity, calendar, achievements, and the offline shop entry point in the GF `115.02` client. See [First Login and Client Panels](docs/CLIENT_UI.md).
- [x] Verify the empty native store category and product streams through encrypted loopback
- [x] Verify the native store and Dressing Room contract responses and cancellation through encrypted loopback
- [x] Populate the local **TERA Shop** (`/shop`) from GF `115.02` DataCenter (`VIPShop` + `StyleShopItemList`, 1,337 items) with category filtering, search, and live inventory delivery (`POST /api/shop/buy`)
- [x] Document wire layouts for native store categories, products, tags, item IDs, and subproducts
- [x] Exercise the server-initiated native store contract and empty stream through encrypted loopback with `!tikat`
- [x] Observe the GF Tikat Shop type-63 activation and cancellation requests
- [ ] Observe GF Dressing Room activation and validate Tikat category and product field meanings with a small local catalog before streaming all 1,337 items
- [ ] Confirm native item details, currency and purchase behavior, and Dressing Room preview with the GF desktop client

## Phase 6 — Gameplay Fidelity

- [x] Apply authored skill HP costs, action hit-immunity windows and stack-triggered attack-speed effects.
- [x] Preserve nearby quest guide placements and start movies reached through quest territories.
- [ ] Check the guide facing and telegraph edges on the GF desktop. Expand collision to match vertical boundaries and action-specific hit cylinders.

The [gameplay fidelity audit](docs/STATUS.md#gameplay-fidelity-audit) describes the behavior behind these milestones.

- [x] Implement reusable territory triggers, acknowledged movies, atomic quest travel, and private encounter phases with delayed spawn and cleanup. Exercise isolation and travel resumption through encrypted loopback.
- [x] Resolve multi-impact skills and server-tracked projectile launches. Support configured shared cooldowns, NPC behavior, respawn rules and obstacle-aware movement.
- [x] Use catalog projectile timing and visual skill IDs for Fireball, apply per-area target caps, reconcile dash movement, and link phased NPC visuals to work objects.
- [x] Decode linked endpoint and target lists, validate projectile reports against active launches, and reject dash updates through configured blockers.
- [x] Dispatch work-object scripts, use explicit work teleport bindings, and clear kill markers when their objectives finish.
- [ ] Observe GF launch and hit timing, damage numbers, NPC HP bars, quest markers, and work-object effects on desktop with the current cache schema.
- [x] Load declarative NPC phase bounds, fallback placement, work effects, and optional visual aliases. Import compatible NPC and work definitions from local data.
- [x] Configure the opening quest and movie by zone and import work-object headings for unambiguous placement matches.
- [ ] Resolve remaining phase records with missing or incompatible GF quest references as their quests gain runtime support. Verify work spawn positioning and area effects in desktop play.
- [x] Read GF normal and class-filtered quest payouts. Support configured XP requirements, party credit, per-template loot and pickup reservations.
- [x] Provide configurable gathering, crafting, NPC merchant transactions, companion registration and summon state, revive destinations, upgrades, a personal vault and broker settlement.
- [x] Start Stepstone quest `59906` on private instance entry, evaluate its movement territory, and restore the active phase on reconnect. Run the Argon wave and boss phases, then handle the movie acknowledgement and final return.
- [x] Apply authored NPC hit timings and areas independently. Limit NPC combat and movement replication to viewers and activate the configured `59906` actor waves and delayed boss by saved task.
- [x] Import compatible normal-mode attack works and flee, run class-specific mana recovery, and send an incremental quest packet after kill credit.
- [x] Exercise the type-33 item-mix start, wrong-ID rejection and timed execution over encrypted loopback.
- [ ] Confirm the native type-33 opening payload, the boss stack counter semantics and quest marker removal on GF desktop. Extend AI coverage to anger patterns, scripted actions and unsupported target selectors.
- [x] Use catalog movement speeds, shared consumable cooldown groups and item-mix timing. Correct the GF damage meter death/revive and abnormality layouts.
- [ ] Confirm the private encounter spawn, announcement and despawn on GF desktop. Verify the boss stack counter, item-mix contract exchange and client kill-marker refresh.
- [ ] Observe the Shadetree objective, NPC alert and aggro indicator, and boss scene on GF desktop. Verify the optional encounter device event and other cinematic details against the client.
- [x] Import untimed item deliveries and apply their inventory changes with quest progression. Verify `59911` task 6 at the native NPC in Velika and persist both riding books from the payout through encrypted loopback.
- [ ] **Quest event coverage.** Dispatch supported movement, movie, teleport, item-use, and delivery tasks by type. Preserve unknown objectives for investigation, and persist quest transitions with their required effects. Verify the continuous route through the later Stepstone quests to Velika, including the `59911` movie and Pegasus travel.
- [ ] **GF combat and NPC behavior.** Retest Fireball rendering, Backstep and Anya's Doll on desktop. Establish the projection geometry of other skill categories, shared cooldowns, encounter-specific AI and map collision.
- [ ] **GF progression and loot.** Verify reward-choice UI, XP thresholds, per-template loot rules, pickup rights, and party credit.
- [ ] **Native GF services.** Verify the merchant basket, companion manager, crafting, equipment upgrades, vault, and broker panels against the configured server flows.
- [ ] **Later gameplay.** Implement the persistent equipment progression, storage, trade, broker and guild flows exercised by GF. Extend encounter instances to party dungeons, with eligibility, completion, and reset rules.
