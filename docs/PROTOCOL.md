# TERA GF 115.02 Network & Launcher Protocol

## 1. Launcher IPC (`WM_COPYDATA`)

Unmodified `TERA.exe` (GF `115.02`) locates a launcher window with class `LAUNCHER_CLASS` and title `LAUNCHER_WINDOW`, and exchanges synchronous `WM_COPYDATA` (`0x004A`) messages. The launcher **must** return `TRUE (1)` for all `WM_COPYDATA` events.

| Client → Launcher (`dwData`) | Purpose | Launcher → Client Reply (`dwData`) | Payload Format |
| :--- | :--- | :--- | :--- |
| `1` | Request account name | `2` | Raw UTF-16LE bytes (no null terminator) |
| `3` | Request session ticket | `4` | Raw UTF-8 bytes (no null terminator) |
| `5` | Request server list | `6` | Protobuf `ServerList` (`proto2`, UTF-16LE string fields; omit `host` when IPv4 `address` is non-zero) |
| `7` | Enter lobby / world | `8` | Echo request payload back |
| `1000` | Game process started | *(none)* | Client path (520 bytes) |
| `1001` / `1003` | Engine / lobby ready | *(none)* | Empty |
| `1002` | Game exiting | *(none)* | Empty |

Launch command line: `TERA.exe -LANGUAGEEXT=EUR`.

## 2. TCP Handshake & Pike Stream Cipher

1. Server immediately sends 4 unencrypted bytes: `01 00 00 00`.
2. Client sends `clientKey1` (128 bytes); server sends `serverKey1` (128 bytes).
3. Client sends `clientKey2` (128 bytes); server sends `serverKey2` (128 bytes).
4. Session key derivation (`ShiftRight` / `ShiftLeft` are cyclic 128-byte rotations):
   - `c2sKey = ShiftRight(serverKey1, 67) ^ clientKey1 ^ ShiftLeft(clientKey2, 29)`
   - Initialize `clientToServer = Pike(c2sKey)`.
   - `s2cKey = clientToServer.Apply(ShiftRight(serverKey2, 41))` (advances `clientToServer` by 128 bytes).
   - Initialize `serverToClient = Pike(s2cKey)`.
5. `Pike` key expansion:
   - 680-byte buffer: `buf[0] = 128`, `buf[1..679] = key[i % 128]`.
   - 34 rounds (`offset = 0, 20, ..., 660`): compute SHA-0 (no 1-bit rotation in message schedule) over all 680 bytes and write the 5 state words as little-endian `uint32` into `buf[offset..offset+20]`.
   - Load 3 registers of sizes `55` (tap `31`), `57` (tap `50`), `58` (tap `39`).
   - Majority clocking on carry bits; each stepped register computes `(sum, carry) = overflowing_add(buf[pos1], buf[pos2])` without mutating `buf`; output word is `r0.sum ^ r1.sum ^ r2.sum`.

## 3. Packet Framing

Every encrypted packet starts with a 4-byte little-endian header:
- `uint16 length` — total packet size in bytes (including the 4-byte header)
- `uint16 opcode` — packet opcode ID

Variable-length fields use absolute `uint16` offsets from byte 0 of the packet:
- **Strings:** null-terminated UTF-16LE.
- **Linked arrays:** header `(uint16 count, uint16 firstOffset)`; each element begins with `(uint16 hereOffset, uint16 nextOffset)`.

## 4. Core GF `115.02` Opcodes

| Opcode Name | ID | Direction | Status |
| :--- | ---: | :--- | :--- |
| `C_CHECK_VERSION` | `19900` | C→S | Implemented |
| `S_CHECK_VERSION` | `19901` | S→C | Implemented |
| `C_LOGIN_ARBITER` | `40075` | C→S | Implemented (verifying live layout) |
| `S_LOADING_SCREEN_CONTROL_INFO` | `44204` | S→C | Implemented |
| `S_REMAIN_PLAY_TIME` | `50996` | S→C | Implemented |
| `S_LOGIN_ARBITER` | `43140` | S→C | Implemented |
| `S_LOGIN_ACCOUNT_INFO` | `56026` | S→C | Implemented |
| `C_GET_USER_LIST` | `49866` | C→S | Implemented |
| `S_GET_USER_LIST` | `39197` | S→C | Empty lobby stub |
| `C_SET_VISIBLE_RANGE` | `38644` | C→S | Mapped |
| `C_HARDWARE_INFO` | `43849` | C→S | Mapped |
| `C_CAN_CREATE_USER` / `S_CAN_CREATE_USER` | `41834` / `51407` | C↔S | Mapped |
| `C_CREATE_USER` / `S_CREATE_USER` | `61692` / `21098` | C↔S | Mapped |
| `C_SELECT_USER` / `S_SELECT_USER` | `42040` / `58624` | C↔S | Mapped |
| `S_LOGIN` / `S_LOAD_TOPO` / `S_SPAWN_ME` | `37454` / `47256` / `64411` | S→C | Mapped |
