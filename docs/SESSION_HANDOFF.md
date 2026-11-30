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
4. **SQLite persistence & Character Creation implemented**:
   - Added `Tera.Database` (`SqliteCharacterStore` backed by `data/tera.db`).
   - Implemented `S_CAN_CREATE_USER`, `C/S_STR_EVALUATE_LIST`, `C/S_CHECK_USERNAME`, `C/S_CREATE_USER`, `C/S_DELETE_USER`, `C_CHANGE_USER_LOBBY_SLOT_ID`, `C/S_SELECT_USER`, and full `S_GET_USER_LIST` with appearance/details/shape serialization.
   - 13/13 unit tests passing (`Tera.Crypto.Tests`: 7, `Tera.Protocol.Tests`: 6).

## Next Investigation Target
1. User reconnects to `TeraEmu-115.02`, creates a character in-game, verifies it renders properly in `S_GET_USER_LIST`, and clicks Play (`C_SELECT_USER`).
2. Implement Phase 3 world entry (`S_LOGIN`, `S_LOAD_TOPO`, `C_LOAD_TOPO_FIN`, `S_SPAWN_ME`) so the created character spawns in the world.
