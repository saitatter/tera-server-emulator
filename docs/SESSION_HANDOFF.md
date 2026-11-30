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
3. **Pike stream cipher verified against known-answer test vectors**:
   - Fixed `expanded_key[0] = 128` in `TeraCryptor` SHA-0 key expansion and fixed keystream output to XOR each generator's `Sum` (not `buffer[pos1]`).
   - All 7 unit tests in `Tera.Crypto.Tests` (FIPS 180 SHA-0 + Pike keystream vectors) and 4 unit tests in `Tera.Protocol.Tests` pass.

## Next Investigation Target
1. User clicks **Enter Server** against the restarted `Tera.Server` (with the verified Pike cipher).
2. Capture the live decrypted `C_CHECK_VERSION` (verify reported client/protocol version entries) and `C_LOGIN_ARBITER` (verify exact GF `115.02` field offsets).
3. Complete the login-to-lobby transition (`S_LOGIN_ARBITER` → `C_GET_USER_LIST` → `S_GET_USER_LIST`) so the client reaches Character Select cleanly.
