# Session Handoff

## Current Local Setup
- **Repository:** `C:\Users\saita\Desktop\repos\tera-server-emulator` (branch `main`, C# / .NET 9, AGPL-3.0).
- **Extracted Client:** `C:\Games\Tera-115.02-GF\Tera\Client\Binaries\TERA.exe` (GF EU `115.02` x64, SHA-256 `9fe1a5d6e53a89cca11cb9ea8eb2378e89984edd202cd4ea7e5be0fa71534b95`).
- **Running Server:** `Tera.Server` listens on `127.0.0.1:7801` (game protocol) + `http://127.0.0.1:7802/` (localhost GM Bridge) with 2,156 opcodes mapped, 45 `[PacketHandler]` methods registered, and DataCenter v387463 cached in `data/game_data/` (loads in ~49 ms).
- **User Preference:** Never launch `TERA.exe` / `Tera.Launcher` from the agent's non-interactive background session (the game window does not appear on the user's desktop). The user launches `Tera.Launcher` from their own desktop PowerShell.

## Verified Breakthroughs (2026-11-30)
1. **Unmodified `TERA.exe` (GF `115.02`) boots cleanly through `Tera.Launcher`**:
   - Win32 hidden window (`LAUNCHER_CLASS` / `LAUNCHER_WINDOW`) handles `WM_COPYDATA` events `1`, `3`, `5`, `7`, `1000` and returns `TRUE (1)` for all `WM_COPYDATA` messages.
   - `TeraEmu-115.02` appears in the official Server Selection UI (`PvE | TeraEmu-115.02 | 0 | Low`).
   - Omitting the optional Protobuf `host` field when IPv4 `address` is set resolved the initial `Can't connect to server.` error.
2. **Pike stream cipher verified & live Character Lobby / Creation**:
   - Fixed `expanded_key[0] = 128` in `TeraCryptor` SHA-0 key expansion and XORed each generator's `Sum`.
   - Fixed GF `115.02` `S_GET_USER_LIST` `+22` byte padding before `lobby_slot`.
   - Created character `Ceva` (id=1, Castanic Male Sorcerer) in `data/tera.db`, persisted lobby slot order and coordinates.
3. **DataCenter v387463 decrypted & indexed**:
   - Read-only `DataCenterKeyExtractor` extracts the AES-128-CFB key/IV from `TERA.exe` (RVA `0x11F4AF4`).
   - Parsed all 651 sheet types from `DataCenter_Final_EUR.dat` and cached local TSVs (`data/game_data/`, gitignored): 102 class skill sets, 25,979 NPC templates, 42,002 official world spawns, 2,591 quests.
4. **Live World Entry, Combat, NPC Spawning & Dialogs**:
   - Fixed `C_START_INSTANCE_SKILL` (+16-byte header, `uint64 SkillId`) and `S_ACTION_STAGE` / `S_ACTION_END` (`uint64 SkillId`) — Sorcerer Fireball executes without crashing `TERA.exe`.
   - Fixed `S_SPAWN_NPC.11` layout (`seats`, `parts`, `npcName` pointers, `uint64` party/player IDs, `uint16 bgTeam`, `int32 remainingEnrageTime`, `int16 hpLevel`, trailing `bool`) and verified official world NPCs + `C_NPC_CONTACT` -> `S_DIALOG`.
   - Added finite/subnormal coordinate validation in `ClientSession.UpdatePosition` and verified ground-level coordinates from `spawns.tsv` (`!velika` -> `7005 (889, 4132, 1777)`).
5. **GM Command System & Borderless WebView2 Launcher**:
   - Unified `GmCommandService` powers both in-game `!` chat commands (`!velika`, `!stepstone`, `!highwatch`, `!lumbertown`, `!unstuck`, `!pos`, `!tp`, `!spawn`, `!npcs`, `!heal`, `!level`, `!players`, `!broadcast`) and the localhost HTTP GM Bridge (`http://127.0.0.1:7802/`).
   - Upgraded `Tera.Launcher` to a borderless **WebView2 (HTML/CSS/JS)** desktop launcher that dynamically loads the local TERA `Splash.bmp` artwork, integrates the GM Console, Settings/Flags, and live `WM_COPYDATA` IPC logs.
   - 15/15 unit tests passing (`Tera.Crypto.Tests`: 7, `Tera.Protocol.Tests`: 7, `Tera.DataCenter.Tests`: 1).

## Next Investigation Target
1. User tests the new WebView2 `Tera.Launcher` (Play, GM Console live commands, Settings, IPC Logs) against running `Tera.Server`.
2. Expand combat damage calculation (`S_EACH_SKILL_RESULT`, mob HP/death/respawn), inventory/equipment (`S_INVEN`, `C_EQUIP_ITEM`), and quest acceptance/progression (`S_QUEST_INFO`).
