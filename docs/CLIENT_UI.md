# First Login and Client Panels

These notes cover the Gameforge EU PC client `115.02`, paired with DataCenter revision `387463`. Community references explain what players should see. Packet logs, local DataCenter records, and loopback tests establish what this server sends and persists.

## Stepstone Isle and Tiaran's Bark

The opening quest, **To Help by Gathering**, asks the player to talk to Glennock, interact with Tiaran's Root, and return to Glennock with the sample. The first objective can advance during NPC contact. Once the root is available, move close to it and use the client interaction prompt. [TERA Wiki quest walkthrough](https://tera.fandom.com/wiki/Quest%3ATo_Help_by_Gathering)

The local DataCenter associates quest `59901`, task 2, with work-object template `81809`, three possible locations in zone 5, and a 1,000 ms preparation time. The server spawns those objects for characters on task 2. It accepts nearby interactions, then persists task 3 as the state representing the collected quest sample. The sample is quest state, so the bag has no physical item to drag. Contact with the declared delivery NPC enables turn-in. A return to the lobby and re-entry restores the current step.

The live client previously sent `C_NPC_CONTACT` followed by `C_DIALOG_EVENT` after receiving `S_DIALOG`. The server used to encode the dialog with an older field order and immediately close it on the event. It now sends the `S_DIALOG.5` layout, preserves the interaction on that event, and computes NPC spawn indicators from the character's active and available quests. The deployed retest produced a 28-byte `C_DIALOG` with an out-of-range index under the current 20-byte decoder. Button selection and overhead marker rendering still need verification. [Dialog definition](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_DIALOG.5.def) · [Work-object spawn](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_SPAWN_WORKOBJECT.3.def)

## Inventory and Starting Equipment

The wiki describes 40 bag slots for a fresh character. The emulator currently exposes its existing 72-slot bag, including any items already persisted in that range. A real client reported `0/0` while the old build was already sending three consumable stacks. The updated route sends `S_INVEN_USERDATA` and separate inventory and equipment snapshots. An explicit request echoes the request flag and returns the requested container. [TERA Wiki inventory](https://tera.fandom.com/wiki/Inventory) · [Inventory metadata](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_INVEN_USERDATA.2.def) · [Item list](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_ITEMLIST.7.def)

Fresh emulator characters receive consumables. Equipment already in SQLite is sent in the character's login appearance and equipment container. The original GF `115.02` class-specific starting kit remains unverified.

## Achievements, Calendar, and Shop

| Panel | Local server behavior |
| :--- | :--- |
| Achievements | Sends the catalog count for the character's class at world entry and on request. Supported single-quest completion conditions are reported with persisted completion times. The local DataCenter links achievement `5991` to quest `59901`. Other achievement conditions and reward claims are open work. [Achievement list definition](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_LOAD_ACHIEVEMENT_LIST.3.def) |
| Calendar | Returns the current UTC month's calendar weeks in `S_EVENT_GUIDE`. The local schedule has zero active events and zero attendance rewards. [Calendar definition](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_EVENT_GUIDE.4.def) |
| Shop and account items | The local web-shop handler returns the loopback status page URL `http://127.0.0.1:7802/shop`. Coupon and claimable-item requests return empty lists. Product catalogs, store purchases, and the observed contract request still need separate server routes. [Shop response definition](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_SHOW_AWESOMIUMWEB_SHOP.1.def) |

## Retesting

Use the updated headless server and the desktop launcher. Re-enter the existing character, open the inventory, and interact with the active quest NPC or root. Test the calendar, achievements, and shop separately so that the log identifies which request opens each panel. The encrypted loopback tests cover packet exchange and persistence. A desktop client is needed to confirm visible UI behavior.
