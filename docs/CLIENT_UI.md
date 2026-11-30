# First Login and Client Panels

These notes cover the Gameforge EU PC client `115.02`, paired with DataCenter revision `387463`. Community references explain what players should see. Packet logs, local DataCenter records, and loopback tests establish what this server sends and persists.

## Stepstone Isle and Tiaran's Bark

The opening quest, **To Help by Gathering**, asks the player to talk to Glennock, interact with Tiaran's Root, and return to Glennock with the sample. The first objective can advance during NPC contact. Once the root is available, move close to it and use the client interaction prompt. [TERA Wiki quest walkthrough](https://tera.fandom.com/wiki/Quest%3ATo_Help_by_Gathering)

The local DataCenter associates quest `59901`, task 2, with work-object template `81809`, three locations in zone 5, and a 1,000 ms preparation time. Its social motion `78` is the looping collection motion `Craft_energy`. The emulator starts and stops that motion during nearby interactions and persists task 3 when collection succeeds. The task names the sample through a quest flag string and supplies an icon. The emulator holds the sample in quest state, publishes a quantity of one in the quest tracker, and reports collection in system chat. Contact with Glennock makes the quest ready for turn-in. The current step and sample quantity are restored on re-entry without a database reset.

The GF client opened Glennock's dialog and sent a 28-byte `C_DIALOG`. The local `S1UI_VillagerDialog.gpk` movie treats text after `#` as a keyboard shortcut and attempts to localize it. The server now uses titles from the client DataCenter in its buttons and checks the single prerequisite linking `59902` to `59901`. After the update, the GF desktop client used the corrected button flow to turn in `59901` and accept the next quest. The server recorded completion in SQLite and sent a level update and achievement `5991`. The tracker count and motion are verified through encrypted loopback. Their visible presentation and overhead markers still need a desktop check. [Dialog definition](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_DIALOG.5.def)

## Inventory and Starting Equipment

The wiki describes 40 bag slots for a fresh character. The emulator currently exposes its existing 72-slot bag, including any items already persisted in that range. A real client reported `0/0` while the old build was already sending three consumable stacks. The updated route sends `S_INVEN_USERDATA` and separate inventory and equipment snapshots. An explicit request echoes the request flag and returns the requested container. [TERA Wiki inventory](https://tera.fandom.com/wiki/Inventory) · [Inventory metadata](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_INVEN_USERDATA.2.def) · [Item list](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_ITEMLIST.7.def)

Fresh emulator characters receive consumables. Equipment already in SQLite is sent in the character's login appearance and equipment container. The original GF `115.02` class-specific starting kit remains unverified.

## Achievements, Calendar, and Shop

| Panel | Local server behavior |
| :--- | :--- |
| Achievements | Sends the catalog count for the character's class at world entry and on request. Supported single-quest completion conditions are reported with persisted completion times. The local DataCenter links achievement `5991` to quest `59901`. Other achievement conditions and reward claims are open work. [Achievement list definition](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_LOAD_ACHIEVEMENT_LIST.3.def) |
| Calendar | Returns the current UTC month's calendar weeks in `S_EVENT_GUIDE`. The local schedule has zero active events and zero attendance rewards. [Calendar definition](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_EVENT_GUIDE.4.def) |
| Web shop and account items | `C_SHOW_AWESOMIUMWEB_SHOP` returns the loopback URL `http://127.0.0.1:7802/shop`. A desktop client sent the subsequent web-counting telemetry. Coupon and claimable-item requests return empty lists. [Web-shop response](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_SHOW_AWESOMIUMWEB_SHOP.1.def) |
| Tikat Shop | Gameforge's native currency shop. The server answers `C_REQUEST_INGAMESTORE_PRODUCT_LIST` with an empty category stream followed by an empty product stream. The GF menu activation, populated catalog, and transactions need further evidence. [Tikat Shop behavior](https://tera.fandom.com/wiki/Tikat_Shop) · [Product end definition](https://github.com/tera-toolbox/tera-data/blob/51fa2a45b57156c4a6d88d4215f9babe6b3e95c4/definitions/S_INGAMESHOP_PRODUCT_END.1.def) |
| Dressing Room | The installed `S1UI_StyleShop.gpk` movie receives its show event from the native client and sends local preview actions. DataCenter has 1,248 entries in `StyleShopItemList`. The TW server archive identifies a separate style-shop contract of type `77`. The one GF contract request captured so far was type `91`, which the TW binary associates with accessory transformation. Capture the native requests for each menu entry before applying a GF-specific activation sequence. [Dressing Room behavior](https://tera.fandom.com/wiki/Dressing_Room) |

## Retesting

Re-enter an existing character on the bark quest and check the sample counter before turning it in to Glennock. A fresh character can also verify the root animation. Open Tikat Shop and Dressing Room one at a time so the server log can associate each interaction with its request.
