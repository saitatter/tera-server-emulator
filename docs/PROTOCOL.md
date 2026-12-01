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
| `C_LOGIN_ARBITER` | `40075` | C→S | Observed with the official client in the local login flow |
| `S_LOADING_SCREEN_CONTROL_INFO` | `44204` | S→C | Implemented |
| `S_REMAIN_PLAY_TIME` | `50996` | S→C | Implemented |
| `S_LOGIN_ARBITER` | `43140` | S→C | Implemented |
| `S_LOGIN_ACCOUNT_INFO` | `56026` | S→C | Implemented |
| `C_GET_USER_LIST` | `49866` | C→S | Implemented |
| `S_GET_USER_LIST` | `39197` | S→C | SQLite-backed character list, observed in the lobby |
| `C_SET_VISIBLE_RANGE` | `38644` | C→S | Mapped |
| `C_HARDWARE_INFO` | `43849` | C→S | Mapped |
| `C_CAN_CREATE_USER` / `S_CAN_CREATE_USER` | `41834` / `51407` | C↔S | Implemented |
| `C_CREATE_USER` / `S_CREATE_USER` | `61692` / `21098` | C↔S | Observed creating a character |
| `C_SELECT_USER` / `S_SELECT_USER` | `42040` / `58624` | C↔S | Observed selecting a character |
| `S_LOGIN` / `S_LOAD_TOPO` / `S_SPAWN_ME` | `37454` / `47256` / `64411` | S→C | Observed on world entry |

## 5. Client Evidence and Headless Coverage

- The target identity is the executable SHA-256 in [Status](STATUS.md). On the packed file, REA with Ghidra 12.1.4 decompiled the PE entry at VA `0x143EAB058`. The decoded function is 391 bytes and contains bit-stream decoding and back-reference copying consistent with a decompression stub. Evidence `ev_874b6a83a5bd2b47d943c2e1dd758cca486ba74be53b87fa79e07790d7b4feb2`.
- A search for `C_RETURN_TO_LOBBY`, `S_RETURN_TO_LOBBY`, `S_EACH_SKILL_RESULT`, and `S_SPAWN_USER` returned zero matches in Ghidra's defined-string inventory. The search covers defined strings in the packed file, and the corresponding gameplay handlers remain unresolved. Evidence `ev_ba888a0a441797286face83aed4fd5306489a71150a18c10c14c01ae34dc7199`.
- The tera-arise serializer independently describes header-relative offsets and per-element links for arrays. It was consulted as protocol documentation. [tera-arise packet serialization](https://github.com/tera-arise/arise/blob/d7dce4ea3286b5415aa2ec5d25e893f3825e0237/src/shared/game/Net/Serialization/TeraGamePacketSerializer.cs)
- The current server accepts `C_LOAD_TOPO_FIN` while awaiting a zone load and handles `C_RETURN_TO_LOBBY` with the existing header-only `S_RETURN_TO_LOBBY` schema. The loopback tests exercise these paths with a synthetic client. Live verification remains open for return-to-lobby, `S_EACH_SKILL_RESULT`, `S_SPAWN_USER`, `S_SPAWN_DROPITEM`, and `S_QUEST_INFO`.
- `TERA_OPCODE_MAP` overlays the built-in GF `115.02` numbers by canonical name. Incoming dispatch and outgoing headers use the resulting map. Collisions fail at startup. Packet body layouts use the GF `115.02` schemas.

## 6. NPC, Revive, and Equipment Evidence

- `S_NPC_LOCATION.3` carries the previous position, heading, speed, destination, and movement type for one NPC. The server sends moves to players already tracking the NPC and tests respawn at the original position with the same ID. [Movement definition](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_NPC_LOCATION.3.def)
- The server sends `S_SHOW_REVIVE_UI.1` after the dead `S_CREATURE_LIFE` state. For its supported `C_REVIVE_NOW` type `0`, it restores vitals at the current position. Safe-haven destinations and the UI string's meaning require client evidence. [Revive request](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/C_REVIVE_NOW.2.def) · [Revive UI](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_SHOW_REVIVE_UI.1.def)
- `C_USE_ITEM.3` includes destination and origin vectors before the angle. The equip and unequip acknowledgements each carry two 64-bit fields. The server sends the selected character's game ID and the persisted item ID, then refreshes both inventory containers. Headless tests verify that mapping. The client's interpretation of the item ID and appearance updates still need live confirmation. [Use item](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/C_USE_ITEM.3.def) · [Equip](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_EQUIP_ITEM.1.def) · [Unequip](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_UNEQUIP_ITEM.2.def)
- REA/Ghidra's defined-string search in the packed GF `115.02` image returned zero matches for the NPC movement, revive, equip, and unequip packet labels. The layouts above come from community packet definitions. Headless tests exercise the emulator's implementation. Evidence `ev_42ce641044ce93afc8f4b3b9fdbce8cb4aa722cb4dc9f40762afd3e01a8e534d`.

## 7. Progression, Item, and Social Evidence

| Flow | Current evidence and unresolved scope |
| :--- | :--- |
| Quest progression | DataCenter `387463` has task IDs and links under `Quest/Tasks`. It provides per-target counts for `사냥Task`, shared counts for `그룹사냥Task`, and NPC pairs for simple `방문Task`. Quest `59901` links work-object collection to a flag item delivery. The task array in `S_QUEST_INFO.2` carries current counts in objective order. [Quest packet](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_QUEST_INFO.2.def) |
| Skill progression | `C_SKILL_LEARN_LIST` currently returns an empty list. The documented response includes per-skill prerequisites, required items, level, and cost. `C_SKILL_LEARN_REQUEST` and `S_SKILL_LEARN_RESULT` are mapped. Catalog links and learn-result behavior still need evidence. [Skill list definition](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_SKILL_LEARN_LIST.2.def) |
| Items and equipment | Local `ItemData` exposes item category, requirements, stack limits, and `linkEquipmentId`. The existing local equipment route uses slot 1. Category-to-slot rules, linked stats, persistent shop transactions, and peer appearance updates require additional data and client evidence. |
| Social contracts | `C_REQUEST_CONTRACT.1` includes a type, target name, and opaque data, and `S_REQUEST_CONTRACT.2` adds participants, a contract ID, and timing fields. Party membership currently has a local GM entry point. Native invitations still need confirmation of the party type, acceptance/cancellation packets, and expiry rules. [Request](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/C_REQUEST_CONTRACT.1.def) · [Server contract](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_REQUEST_CONTRACT.2.def) |

## 8. Live First-Login Findings

The original GF `115.02` client completed version check, login, topology loading, movement, and NPC contact. The trace shows `C_DIALOG_EVENT` immediately after the dialog response and the old server's corresponding `S_DIALOG_CLOSE`. It also confirms 21-byte `C_SHOW_ITEMLIST` requests and separate requests for coupon and claimable-item lists. The updated schemas, local behavior, and retest checklist are in [First Login and Client Panels](CLIENT_UI.md).

### TW `100.02` server archive comparison

The user supplied a local server archive containing a TW `100.02` `WorldServer.exe` with SHA-256 `b977bf0055be2f968fcca7555f8f554b29856ffe8f371e4a10ff97a0c216d17a`. The observations below came from static disassembly. The implementation uses the GF `115.02` opcode map, and the older binary was never started.

| Anchor (image base `0x140000000`) | Observation |
| :--- | :--- |
| `0x14030f560` | The dialog handler checks a minimum size of 28 bytes. It compares the dialog ID at full-packet byte 12, dispatches the index at byte 16, and reads two more 32-bit fields at bytes 20 and 24. The leading 64-bit field is treated as opaque by the emulator. The GF request length was also observed live. |
| `0x140a2a898` and `0x140b54a10` | The quest update serializes an ordered array of 32-bit objective counts. Each element includes the ordinary four-byte linked-array header. |
| `0x1403292f0` and `0x140cfaf20` | The direct native store request begins and ends category and product streams. The constructors write one byte with value `1` for each boundary in this flow. |
| `0x140395b29`, `0x140cad360` and `0x140696f50` | The contract dispatch table routes type `63` to the native store, `77` to style shop, and `91` to accessory transformation. The type field is at GF full-packet byte 18, as observed for the type-`91` request. |
| `0x1406cbc70`, `0x140cfeaa0` and `0x140690d10` | The solo contract sends `S_REQUEST_CONTRACT`. The native store supplies request data and streams its catalog. Style Shop supplies a four-byte promotion state and sends a linked list of marked products. The emulator uses the standard preview state and empty catalogs. GF Dressing Room menu activation still needs a desktop trace. |

Work-object template `81809` is linked to quest `59901`, task 2, by the client DataCenter's `WorkObjectData`. Achievement `5991` has a single active check condition pointing to that quest. An isolated TCP test using the real catalog completed the visit, work-object interaction, delivery, and turn-in. The server reported the corresponding achievement and timestamp. The work-object interaction and updated panel rendering remain to be observed in the desktop client.

### Native store wire layouts in TW `100.02`

Ghidra 12.1.4 resolved the serializers in the TW `WorldServer.exe` identified above. The initialization at `0x140091fb0` reserves the two-byte length. The write routines at `0x140070070`, `0x1400701d0`, and `0x1400703e0` establish the two-byte, four-byte, and terminated UTF-16LE writes. The offsets below are decimal and relative to each client packet's own header.

| Packet | UTF-16LE string offset slots | 32-bit field positions | Minimum fixed bytes | Serializer |
| :--- | :--- | :--- | ---: | :--- |
| `S_INGAMESHOP_CATEGORY_DATA` | 4, 6, 8 | 10, 14 | 18 | `0x140ca98d0`, `0x140c8e5c0` |
| `S_INGAMESHOP_PRODUCT_DATA` | 4, 6, 8, 10, 12, 14, 16, 18 | 20, 24, 28, 32, 36, 40 | 44 | `0x140caf530` |
| `S_INGAMESHOP_PRODUCT_TAG` | 4, 6 | | 8 | `0x140ca9f50` |
| `S_INGAMESHOP_PRODUCT_ITEMID` | 4, 6 | | 8 | `0x140ca9d00` |
| `S_INGAMESHOP_PRODUCT_SUBPROD` | 4, 6, 8 | 10 | 14 | `0x140ca9df0`, `0x140c8e1f0` |

- The direct and contract senders at `0x140cfaf20` and `0x140cfeaa0` emit the category stream before the product stream. Each product can be followed by tag, item-ID, and subproduct records before the next product. The wrappers assemble these as independently framed client packets inside the original server's internal relay.
- The database ingest routines at `0x140bf2ab0` and `0x140bf2e10` index categories and products by their first string. The first strings in the tag, item-ID, and subproduct packets identify the owning product. The TW detail request at `0x140328fc0` reads a string offset at byte 4 and looks up that product key at `0x140bd2170`. The client-facing packets use two-byte string offsets. The database-side `DBS_INGAMESHOP_*` records use four-byte string offsets.
- The remaining string meanings, numeric values, and item-ID string syntax require evidence before streaming the local catalog. The installed GF client SHA-256 matched [Status](STATUS.md). GF acceptance of the TW layouts requires a desktop test.
- A GF desktop trace sent a 36-byte `C_REQUEST_CONTRACT` with type 63 and later a 20-byte `C_CANCEL_CONTRACT`. TW `0x140305a60` reads contract type and ID at bytes 12 and 16. The cancellation handler uses those offsets.

### TW style purchases and companion requests

| Request | TW observation |
| :--- | :--- |
| `C_STYLE_SHOP_BUY_REPUTATION_ITEM` and `C_STYLE_SHOP_BUY_TCAT_ITEM` | `0x14033b0f0` and `0x14033b200` require at least 16 bytes, read the 32-bit item selection at byte 12, and require the caller's type-77 contract. The TCAT acknowledgement at `0x140691670` adds a single byte. The reputation success packet at `0x1406916f0` is header-only. |
| `C_BUY_INGAMESTORE_TCATPRODUCT` | `0x140305610` requires at least 24 bytes. It checks the type-63 contract ID at byte 12 and forwards two 32-bit values at bytes 16 and 20. The money-product request has a separate handler at `0x140305450`. |
| `C_REQUEST_SERVANT_INFO_LIST` | `0x14032d460` requires 13 bytes and forwards the byte at offset 12. |
| `C_REQUEST_SPAWN_SERVANT` | `0x14032daf0` requires 24 bytes and forwards the 32-bit value at byte 12 and the 64-bit value at byte 16. |
| `C_REQUEST_DESPAWN_SERVANT` and `C_SHOW_PETMANAGER` | `0x140327830` requires 12 bytes and looks up the current servant. `0x140334970` queries pet-manager state without reading a request field. |

### Skill cooldowns and NPC quest markers

- GF DataCenter `387463` supplies individual skill timers in `SkillData/Skill/Precondition.coolTime` in milliseconds and charge limits in `maxStack`. The catalog indexes positive timers by character template and skill ID. For template `10813`, skills `60199`, `140199`, and `160199` have 12,000, 4,000, and 8,000 ms timers. The emulator spends available charges, recharges them in order, and sends `S_CANNOT_START_SKILL` if no charge is ready. The GF cooldown packet carries the 64-bit player skill ID, the duration, used charge count, and next-charge timer. [Cooldown packet definition](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_START_COOLTIME_SKILL.4.def) · [Cast rejection definition](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_CANNOT_START_SKILL.4.def)
- The GF Glaiver desktop trace sent `140100` for the dodge. Its actual cast row has no individual cooldown and costs 100 MP. The learned `140199` row redirects to `140100` through `ConnectSkill.redirectSkill` and carries the 4,000 ms timer. The server applies the bar skill's timer to a uniquely linked default redirect and deducts `Precondition/Cost.mp` from the actual cast. It rejects insufficient-MP casts before consuming a charge. The dodge declares `Action/MoveInvincible` from 0 to 1,000 ms and has zero attack. The server models the immediate invulnerability window and excludes this zero-attack counter from generic damage. GF also sent a 24-byte `C_CANCEL_SKILL`. TW `0x1403066f0` reads the skill at byte 12 and the cancellation reason at byte 20.
- TW marker serializers at `0x141004820` and `0x140fb8ab0` write a 64-bit NPC game ID at byte 4, a 32-bit marker at byte 12, and a flag at byte 16. The quest manager at `0x140c72a00` sends this per-NPC update. The mappings at `0x140a12450`, `0x140a123a0`, and `0x140a12320` give ordinary quests values 21, 19, and 4 for available, active, and ready to turn in. The parser at `0x1411c2158` assigns type 1 to missions. The same mappings give missions 13, 11, and 2. GF defines quest `59902` as a mission and points its first task to Anya at hunting zone `599`, template `122`. The older emulator sent the ordinary marker for that mission. The updated route sends the mission value and clears it with 0. Rendered markers need a desktop retest.
- Individual cooldowns and default redirects cover the registered cast requests. Shared categories, conditional redirects, cancellation resets, MP regeneration, skill learning, class resources, targeting arrays, projectiles, and other skill-specific effects remain open. Most actions still use a single stage and a shared damage model.

### NPC dialogue, collection, and inventory movement

| Anchor | Evidence |
|---|---|
| TW `0x140f48c30`, `0x1405780c0`, `0x140f493d0`, and `0x140f49740` | Regular villager text uses type 0, template ID, hunting zone, and text ID. The quest offer and task variants use types 2 and 3. They carry the quest ID and text ID, with the active task ID for type 3. The GF client selects local text from `VillagerDialog` and `QuestDialog`. The catalog matches task text by speaker and dialogue sequence. |
| TW `0x14030afb0`, `0x14030aeb0`, `0x1405ee8f0`, `0x1409e2890`, and `0x1409e27a0` | Collection start carries an eight-byte entity ID. The client end type is at byte 12. The spawn, start, and end serializers agree with the documented collection packets. The GF desktop trace confirmed 12-byte start and 16-byte end requests, a subsequent successful collection, and an 83-byte use-item request. [Spawn collection](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_SPAWN_COLLECTION.4.def) · [Collection result](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_COLLECTION_PICKEND.3.def) |
| TW `0x14031c120` | The 44-byte move request contains the 64-bit player ID at byte 12. Three 32-bit source fields start at byte 20 and the destination fields start at byte 32. Each triple contains container, pocket, and slot. The GF desktop trace showed 44-byte drag requests and the updated server sent a bag snapshot in response. |
| TW `0x1403028c0` | Pocket sort reads a pocket at byte 12 and a linked array of 16-byte elements. Each includes the link header, a 32-bit target slot, and a 64-bit item database ID. The GF desktop sent a 153-byte request with five item rows and seven settings rows. The server applies the valid item order in pocket 0. Encrypted loopback verifies valid and stale sequences. |

GF DataCenter `387463` supplies 14 placements for Sticky Grass collection `402`. Quest `59902` requires item `81251`, recipe `801` uses that grass and Damaged Zo-Zo `81255`, and the delivery consumes Patched Zo-Zo `81253`. The corresponding TW quest supplies the two prior item grants and the tool cleanup on delivery. Its work object `81813` references teleport `5990200`, whose destination matches GF task 10. The emulator uses a three-second collection timer and restores missing prerequisite items at the gathering step for saves created by earlier builds. The GF desktop completed `59902` and entered zone `9827`.

The GF definitions for `59903` and `59904` specify untimed solo kill credit against templates `827:5017` and `827:5019`. The emulator gives this credit to the player who killed the target. For `59904`, GF defines the fence of territory `82700501`. The matching TW territory supplies the vertical margins. The server checks world position inside that fence and applies the next task. GF task `59903:3` has an X coordinate outside the gameplay range, so the tracker uses the catalog NPC spawn.
