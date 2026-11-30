# Session Handoff

## Current Local Setup
- **Repository:** `C:\Users\saita\Desktop\repos\tera-server-emulator` (branch `main`, C# / .NET 9, AGPL-3.0).
- **Extracted Client:** `C:\Games\Tera-115.02-GF\Tera\Client\Binaries\TERA.exe` (GF EU `115.02` x64, SHA-256 `9fe1a5d6e53a89cca11cb9ea8eb2378e89984edd202cd4ea7e5be0fa71534b95`).
- **Server Capabilities:** `Tera.Server` listens on `127.0.0.1:7801` and `http://127.0.0.1:7802/`. The source registers 2,156 mapped opcodes with 144 routes or send sites. Cache schema 5 adds 26,647 individual skill cooldown entries from GF DataCenter v387463. The cache also contains class and level skill unlocks, item and mount links, per-objective quest data, and 1,337 local shop items.
- **Deployed Build:** The headless server on port 7801 runs from `data/server-builds/20261130-231508/` and writes to `data/tera-server-20261130-231508.stdout.log`. It rebuilt schema 5 from the installed DataCenter and loaded the existing SQLite database. The localhost endpoint returned HTTP 200 for `/api/status`, `/shop`, and `/api/shop/catalog`.
- **User Preference:** Never launch `TERA.exe` / `Tera.Launcher` from the agent's non-interactive background session (the game window does not appear on the user's desktop). The user launches `Tera.Launcher` from their own desktop PowerShell.

## Latest Work on 2026-11-30

- The user reported missing skill cooldowns and NPC overhead quest markers. The server now applies individual DataCenter cooldowns and charges, rejects casts while all charges recharge, and sends the GF cooldown packet. It also sends per-NPC quest marker updates on spawn and after progress, turn-in, or abandonment. The solution built with zero warnings and errors and all 32 tests passed. A desktop retest remains. [Cooldown and marker evidence](PROTOCOL.md#skill-cooldowns-and-npc-quest-markers)

- Expanded the local TW `100.02`, TW `92.04`, TW `92.03`, and EME `71.03` server releases under the sibling `tera-server-reference` directory. Its archive, Ghidra project, pseudocode, and evidence folders are local. Start with `evidence/artifact-inventory.tsv` and the per-binary `summary.txt` and `functions-*.tsv` files.
- The TW `100.02` Ghidra serializers establish the wire offsets for native store category, product, tag, item-ID, and subproduct messages. The installed GF `115.02` store movies confirm tabs, filters, item details, and pagination callbacks. Dressing Room provides the separate style preview flow. See [Native store evidence](PROTOCOL.md#native-store-wire-layouts-in-tw-10002) for offsets and the TW style-purchase and companion-request anchors.
- Added `!tikat` to send a server-initiated type-63 contract with empty options and catalog. The loopback test confirms cancellation of the preceding contract, the new type and ID, and the complete empty stream. The solution built with zero warnings and errors and all 30 tests passed. Desktop rendering and the product field semantics remain to verify.

- Live desktop testing of `/shop` confirmed Awesomium rendering and real-time item delivery (`183867` Riding Skill: Arctos, `155584` Pet) into `Sdad`'s SQLite inventory, and surfaced two client compatibility bugs:
  1. **`C_USE_ITEM` 83-byte layout**: Static inspection of `WorldServer.exe` (`User::Handler_C_USE_ITEM` at `0x140341380`) proved GF `115.02` / TW `100.02` send an 83-byte packet (`cmp ebx, 0x53`) with `ItemId` at offset `+20 (0x14)` and `DbId` at offset `+24 (0x18)` (+8 bytes compared to `C_USE_ITEM.3.def`). Updated `InventoryHandlers.OnUseItem` to decode both 83-byte and 75-byte layouts, mount vehicles directly via `ItemData.linkSkillId -> SkillData.<Mount vehicleId>`, consume potions/food, equip costumes into proper style/equipment slots, and notify cleanly for pets.
  2. **Class/Level 1 skills**: `GameDataCatalog` previously filtered `SkillData` by `id % 100 == 0`, excluding `Glaiver` (Valkyrie) skills ending in `99` (`10199`, `60199`, `140199`, `160199`). Cache schema 4 now indexes `DefaultSkillSet` and `SkillGetConList` per class and unlocks all active/passive skills for `level <= character.Level` on world entry and `!level`.
  3. Added `!dress` GM command to open the native 3D Dressing Room (`S1UI_StyleShop.gpk`, contract type `77`) directly from chat. Build succeeded with zero warnings/errors and all 30 tests passed.
- Investigated shop catalog sources across the local `TERA Server Files.zip` archives (`SharedDB.bak`, `WebAppDB.bak`, `WebApp`, `Datasheet`) and the installed GF `115.02` `DataCenter_Final_EUR.dat` (v387463). Confirmed that Gameforge's **TERA Shop** (`C_SHOW_AWESOMIUMWEB_SHOP`) was publisher-hosted externally (no cash-shop product table exists in the leaked game server DB backups), whereas the installed GF `115.02` DataCenter contains 536 curated `VIPShop` entries (with official quantities, token prices, mounts, pets, costume boxes, and consumables) and 1,248 `StyleShopItemList` Dressing Room entries, backed by `ItemData` and `StrSheet_Item`.
- Added `ShopCatalogItem` and DataCenter cache schema 3 (`data/game_data/shop_items.json`) indexing **1,337 deduplicated named GF `115.02` shop items** across Costumes (664), Weapon Skins (266), Mounts (146), Boxes & Emotes (114), Accessories (84), Pets (37), Consumables (25), and Other (1).
- Implemented an ES5/Awesomium-compatible local **TERA Shop** UI at `http://127.0.0.1:7802/shop` (`LocalShopPage.cs`), `GET /api/shop/catalog`, and `POST /api/shop/buy` (delivers catalog items directly into the online character's SQLite inventory, refreshes `S_ITEMLIST`, and posts a system chat confirmation). `S_SHOW_AWESOMIUMWEB_SHOP` now passes `?player=<CharacterName>` so the embedded browser binds directly to the active character.
- Added unit and encrypted loopback tests covering `shop_items.json` cache roundtrip and HTTP `/shop` + `/api/shop/catalog` + `/api/shop/buy` live inventory delivery. Build succeeded with zero warnings/errors and all **30 tests** passed.
- Earlier on 2026-11-30: The desktop client interacted with Tiaran's Root and reached the delivery step. The tracker showed zero samples, and Glennock's dialog showed unresolved shortcut labels. The installed GF movie confirmed that `#` introduces a keyboard shortcut. The installed DataCenter confirms that the bark is a quest flag and that root template `81809` uses motion `78`.
- The Downloads archive supplied a TW `100.02` `WorldServer.exe` for static comparison. Its dialog handler established the corrected 28-byte offsets. Its quest update sender established the linked objective count array. Its contract switch linked type `77` to Dressing Room and `91` to accessory transformation. The archive, extracted artifacts, and decompiled output remain local. See [Protocol evidence](PROTOCOL.md#tw-10002-server-archive-comparison).
- Implemented corrected dialog selection, catalog titles, a single-quest prerequisite check, objective counters, collection motion, and the empty native store product stream. The real-catalog smoke confirmed one bark sample in the tracker packet, delivery to Glennock, and persistent quest completion. All 28 solution tests passed, and the build had zero warnings or errors.
- After deployment, the original GF client selected the turn-in button, completed `59901`, and accepted `59902`. The restart preserved the existing character and bark sample. SQLite confirmed completion and a timestamp, and the live trace shows the level-up and refreshed achievement list.
- Continued static analysis of the archive traced the type-`63` native store and type-`77` style contract from dispatch to their response streams. The deployed build replies to both contract types with local empty catalogs, supports cancellation, and passes all 28 tests. The user confirmed that the observed web shop request came from **TERA Shop**. Separate GF activation requests for Tikat Shop and Dressing Room are still pending.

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
1. Recheck the cooldown overlay and cast lockout on a timed skill and verify overhead marker transitions on a quest NPC. A fresh character can also verify Glennock's labels, sample count, collection motion, and inventory capacity. The existing character advanced to `59902`.
2. Capture the native Tikat Shop and Dressing Room menu actions independently in GF `115.02`. Use `!tikat` to test the server-initiated type-63 contract, then validate one category and one product with the GF client before streaming the full catalog. See [First Login and Client Panels](CLIENT_UI.md).
3. Use two desktop clients to check nearby and distant NPC visibility and respawn, `S_SPAWN_USER`, zone changes, and parties. Track remaining quest, equipment, progression, and social flows in [Roadmap](../ROADMAP.md).
