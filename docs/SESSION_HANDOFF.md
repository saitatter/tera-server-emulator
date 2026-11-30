# Session Handoff

## Current Local Setup
- **Repository:** `C:\Users\saita\Desktop\repos\tera-server-emulator` (branch `main`, C# / .NET 9, AGPL-3.0).
- **Extracted Client:** `C:\Games\Tera-115.02-GF\Tera\Client\Binaries\TERA.exe` (GF EU `115.02` x64, SHA-256 `9fe1a5d6e53a89cca11cb9ea8eb2378e89984edd202cd4ea7e5be0fa71534b95`).
- **Server Capabilities:** `Tera.Server` listens on `127.0.0.1:7801` (game protocol) and `http://127.0.0.1:7802/` (localhost GM Bridge) with 2,156 mapped opcodes, 133 implemented registry entries, 65 incoming handlers, and DataCenter v387463 cached in `data/game_data/`.
- **Running Build:** The latest verified headless build runs from the ignored `data/server-builds/20261130-134550/` directory so normal rebuilds can replace the development binaries. Its log is `data/tera-server-20261130-134550.stdout.log`.
- **User Preference:** Never launch `TERA.exe` / `Tera.Launcher` from the agent's non-interactive background session (the game window does not appear on the user's desktop). The user launches `Tera.Launcher` from their own desktop PowerShell.

## Latest Work on 2026-11-30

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
1. Use the desktop client to enter a character, deal damage and loot a monster, then return to the lobby and select the same character. Compare client effects with the local server's packet logs and verify persistence on re-entry.
2. Use two desktop clients to check `S_SPAWN_USER`, zone changes, and parties. Use client-side observations or an existing runtime capture to resolve gameplay layouts if a packet is rejected or its effect differs.
3. Track remaining AI and visibility work, objective-specific quest data, revive/equipment compatibility, and broader feature coverage in [Roadmap](../ROADMAP.md).
