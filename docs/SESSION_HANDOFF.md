# Session Handoff

## Current Local Setup
- **Repository:** `C:\Users\saita\Desktop\repos\tera-server-emulator` (branch `main`, C# / .NET 9, AGPL-3.0).
- **Extracted Client:** `C:\Games\Tera-115.02-GF\Tera\Client\Binaries\TERA.exe` (GF EU `115.02` x64, SHA-256 `9fe1a5d6e53a89cca11cb9ea8eb2378e89984edd202cd4ea7e5be0fa71534b95`).
- **Running Server:** `Tera.Server` listens on `127.0.0.1:7801` with 28 built-in GF `115.02` opcodes.
- **User Preference:** Never launch `TERA.exe` / `Tera.Launcher` from the agent's non-interactive background session (the game window does not appear on the user's desktop). The user launches `Tera.Launcher` from their own desktop PowerShell.

## Verified Breakthroughs (2026-11-30)
1. **Unmodified `TERA.exe` (GF `115.02`) boots cleanly through `Tera.Launcher`**:
   - Win32 hidden window (`LAUNCHER_CLASS` / `LAUNCHER_WINDOW`) handles `WM_COPYDATA` events `1`, `3`, `5`, `7`, `1000` and returns `TRUE (1)` for all `WM_COPYDATA` messages.
   - `TeraEmu-115.02` appears in the official Server Selection UI (`PvE | TeraEmu-115.02 | 0 | Low`).
   - Omitting the optional Protobuf `host` field when IPv4 `address` is set resolved the initial `Can't connect to server.` error.
2. **First live TCP connection & 4×128-byte crypto handshake**:
   - Clicking **Enter Server** connected `TERA.exe` (`127.0.0.1:58525`) to `Tera.Server` (`127.0.0.1:7801`) and completed the unencrypted 4-byte greeting + 4×128-byte key exchange.
3. **Pike stream cipher verified & live Character Lobby reached**:
   - Fixed `expanded_key[0] = 128` in `TeraCryptor` SHA-0 key expansion and XORed each generator's `Sum`.
   - Live client decrypted `C_CHECK_VERSION` (`[0]=387463, [1]=387410`), `C_LOGIN_ARBITER` (`account='dev', patch=9901, lang=6`), `C_GET_USER_LIST`, `C_HARDWARE_INFO`, and `C_CAN_CREATE_USER`.
4. **SQLite persistence & Character Creation verified live**:
   - Created character `Ceva` (id=1, Castanic Male Sorcerer) in `data/tera.db`, rendered in `S_GET_USER_LIST` (580 bytes), and persisted lobby slot order via `C_CHANGE_USER_LOBBY_SLOT_ID`.
5. **World entry, movement, and chat implemented**:
   - Added `WorldPackets.cs` (`S_LOGIN`, `S_LOAD_TOPO`, `S_SPAWN_ME`, `S_CURRENT_CHANNEL`, `C_PLAYER_LOCATION`, `S_USER_LOCATION`, `C_CHAT`, `S_CHAT`, `S_RESPONSE_GAMESTAT_PONG`, `S_SIMPLE_TIP_REPEAT_CHECK`, `S_RETURN_TO_LOBBY`) and `WorldManager.cs`.
   - Added persistent coordinates (`zone_id`, `x`, `y`, `z`, `heading`) to `SqliteCharacterStore` and chat commands (`/pos`, `/velika`, `/tp <zone> <x> <y> <z>`).
   - 14/14 unit tests passing (`Tera.Crypto.Tests`: 7, `Tera.Protocol.Tests`: 7).

## Next Investigation Target
1. User clicks **Play** on `Ceva` to verify live world loading (`S_LOGIN` → `S_LOAD_TOPO` → `C_LOAD_TOPO_FIN` → `S_SPAWN_ME`), movement, and chat/teleport commands.
2. Add `S_PLAYER_STAT_UPDATE`, `S_SPAWN_USER` / `S_DESPAWN_USER` for multi-client visibility, and begin `DataCenter_Final_EUR.dat` reader for NPCs/skills/items.
