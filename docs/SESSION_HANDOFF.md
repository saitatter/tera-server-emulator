# Session Handoff

## Current Setup
- **Repository:** `tera-server-emulator` (branch `main`, C# / .NET 9, AGPL-3.0). Machine-specific paths and local-only notes live in the gitignored `docs/LOCAL_NOTES.md`.
- **Target Client:** GF EU `115.02` x64 (`TERA.exe`, SHA-256 `9fe1a5d6e53a89cca11cb9ea8eb2378e89984edd202cd4ea7e5be0fa71534b95`), configured via `--client` / `TERA_CLIENT_EXE` and `TERA_DATACENTER_PATH`.
- **Server Capabilities:** `Tera.Server` defaults to `127.0.0.1:7801` and `http://127.0.0.1:7802/`. The source registers 2,156 mapped opcodes with **212** routes or send sites. Cache schema 21 includes work-object scripts, explicit teleport bindings, the goat quest phase, refined NPC skill ranges, and `EquipmentData`/`ItemData` combat stats & cooldowns.
- **Latest Additions (2026-12-01):**
  - **Codegen, DataCenter Stats, Abnormalities & Native Merchant**: Added inline struct support (`StyleTransform`) in `PacketGenerator` and replaced remaining `pad<4>`/`pad<36>` schema gaps (`C_REQUEST_CONTRACT`, `S_SKILL_LEARN_LIST`, `S_EACH_SKILL_RESULT`, `S_ITEMLIST`, `S_SHOW_ITEM_TOOLTIP`). Extracted `EquipmentData`/`ItemData` attack/defense/impact/balance/itemLevel/coolTime (`schema=21`) and added per-class `ClassBaseStats` profiles for all 13 classes. Added abnormality stat modifiers, periodic HoT/DoT ticks, and peer AOI sync on `S_SPAWN_USER`. Added native NPC merchant contract type 9 (`C_STORE_BUY_ADD_BASKET`, `C_STORE_SELL_ADD_BASKET`, `C_STORE_COMMIT`, `S_STORE_BASKET`).
  - **Combat, Protocol & Appearance Audit Fixes**: Added `S_SHOW_HP.3` and `S_CREATURE_CHANGE_HP.6` (`AbnormalityId`), enforced NPC attack skill ranges, and aligned GF `115.02` client wire layouts (`C_USE_ITEM`, `C_UNEQUIP_ITEM` with auto-slot, `C_DEL_ITEM`, `C_PRESS_SKILL`, `C_CREST_APPLY`, `C_CREST_APPLY_LIST`, `C_COMPLETE_QUEST`, `C_SOCIAL`, `C_ANS_QUEST_SHARE`, `C_ACCEPT_CONTRACT`, `C_REJECT_CONTRACT`). Fixed equipment slot mapping (`underwear=11`, `belt=20`, `style_foot_print=21`), unified `CharacterAppearance` across `S_LOGIN`/`S_SPAWN_USER`/`S_GET_USER_LIST`/`S_USER_EXTERNAL_CHANGE`, and fixed `LobbyHandlers.ComputeAchievementPoints`.
  - **Architecture & Folder Refactor**: Split `GameDataCatalog` extraction into `Tera.DataCenter/Catalog/`, extracted `IPlayerServicesStore` (removing concrete SQLite downcasts), replaced all 9 circular `Attach*` setters in `GameServer` with `WorldHooks` and constructor injection, extracted `CharacterPersistence` into `Tera.Server/Session/`, and reorganized dot-suffix partial files into domain folders (`Handlers/{World,Combat,Inventory,Quests}`, `Database/Inventory`, `DataCenter/Catalog`).
  - **Persistence, Social & Timed Effects**: Enforced SQLite `WAL`, `foreign_keys`, and `busy_timeout` PRAGMAs across all stores via `SqliteDatabase.OpenConnection()`, injected `ICharacterSettingsStore` directly into `WorldHandlers` and `CombatHandlers`, routed `C_CHAT` by channel, broadcast `S_PARTY_MEMBER_CHANGE_HP`/`S_PARTY_MEMBER_CHANGE_MP`, persisted visited sections (`character_visited_sections`), moved abnormality and campfire expiration onto the simulation loop with refresh/death cleanup, and supported revive types `0/3`.
  - **DataCenter quests**: Permits configured territory starts, explicit scripted effects and prerequisite-linked follow-ups. Unknown effects remain at the active step. The later Stepstone quests still need their declared triggers and effects. [Gameplay fidelity audit](STATUS.md#gameplay-fidelity-audit)
  - **Multiplayer, Combat & Protocol Fixes**: Peer reappearance uses ordered despawn and spawn packets. Cooldown updates and rejections use packed action skill IDs. Ambient critters use terrain-relative GF territory data. The server sends completed mission history and exposes the correct NPC for the saved toy delivery.
  - **Avalonia `Tera.Launcher`**: Native Avalonia UI 11.2.5 (`net9.0`) with 1–4 client windowed multiboxing (`SCREENMODE=2`, primary-monitor clamping).
  - **Verification**: Release build succeeded with zero warnings and errors. The suite passed all 67 tests, including 58 protocol tests.
- **User Preference:** Never launch `TERA.exe` / `Tera.Launcher` from the agent's non-interactive background session (the game window does not appear on the user's desktop). The user launches `Tera.Launcher` from their own desktop PowerShell.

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
