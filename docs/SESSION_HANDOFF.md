# Session Handoff

## Current Local Setup
- **Repository:** `C:\Users\saita\Desktop\repos\tera-server-emulator` (branch `main`, C# / .NET 9, AGPL-3.0).
- **Extracted Client:** `C:\Games\Tera-115.02-GF\Tera\Client\Binaries\TERA.exe` (GF EU `115.02` x64, SHA-256 `9fe1a5d6e53a89cca11cb9ea8eb2378e89984edd202cd4ea7e5be0fa71534b95`).
- **Server Capabilities:** `Tera.Server` listens on `127.0.0.1:7801` (game protocol) + `http://127.0.0.1:7802/` (localhost GM Bridge) with 2,156 opcodes mapped, 120 opcodes implemented across schemas/handlers (62 generated packets), and DataCenter v387463 cached in `data/game_data/` (~49 ms load).
- **User Preference:** Never launch `TERA.exe` / `Tera.Launcher` from the agent's non-interactive background session (the game window does not appear on the user's desktop). The user launches `Tera.Launcher` from their own desktop PowerShell.

## Verified Breakthroughs & Completed Systems (2026-11-30)
1. **Unmodified `TERA.exe` (GF `115.02`) boots cleanly through WebView2 `Tera.Launcher`**:
   - Win32 hidden window (`LAUNCHER_CLASS` / `LAUNCHER_WINDOW`) handles `WM_COPYDATA` events `1`, `3`, `5`, `7`, `1000` and returns `TRUE (1)`.
   - `TeraEmu-115.02` appears in Server Selection and completes Pike stream cipher handshake + character lobby/creation (`data/tera.db`).
2. **DataCenter v387463 decrypted & indexed**:
   - Cached local TSVs (`data/game_data/`, gitignored): 102 class skill sets, 25,979 NPC templates, 42,002 official world spawns, 2,591 quests.
3. **Full Combat, Mob Lifecycle, XP & Leveling**:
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
9. **Automated Tests**:
   - 20/20 unit tests passing (`Tera.Crypto.Tests`: 7, `Tera.Protocol.Tests`: 12, `Tera.DataCenter.Tests`: 1), 0 warnings, 0 errors; 132/2156 opcodes implemented (73 generated packets).

## Next Investigation Target
1. Restart `Tera.Server` with the newly compiled build so the running client exercises live combat damage, monster death/loot drops, inventory potions/equipment, quest acceptance/turn-in, and whispers/party.
2. Observe any GF `115.02` wire layout adjustments needed for `S_EACH_SKILL_RESULT`, `S_SPAWN_USER`, `S_SPAWN_DROPITEM`, or `S_QUEST_INFO` under live `TERA.exe` traffic and refine schemas accordingly.
