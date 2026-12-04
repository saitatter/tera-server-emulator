# Reference audit: inventory, questing and combat

This audit compares the Rust server with the historical TW `100.02` server behavior and the GF `115.02` client data. It covers inventory, questing and combat. Each gap names the client request or data that is missing and what the historical server does with it. Machine-specific anchors stay in the gitignored `docs/LOCAL_NOTES.md`.

## Method

- The historical server handles 549 client packet types. The GF opcode table defines 408 of these that the Rust handler registry does not route. Most belong to systems outside this audit (servants, vendor trade, cards, battlegrounds, guilds).
- The Rust handler registry in `crates/server/src/handlers.rs` was compared against that list for the three areas.
- Quest coverage comes from `unsupported_quests.json` in the generated catalog. That file lists every quest task the extractor cannot map to a supported kind.
- Player skill coverage comes from the `type` of every `SkillData` row in the GF DataCenter.

## Fixed in this pass (2026-12-04)

| Area | Change |
| --- | --- |
| Combat | `C_CAN_LOCKON_TARGET` returns `S_CAN_LOCKON_TARGET`. It accepts a visible living enemy, or a player in the same space, once per target. `C_CANCEL_LOCKON_TARGET` drops the target. `C_START_TARGETED_SKILL` hits every accepted target, including those outside the area radius. Before this, lock-on skills (`movingSkill` such as Arrow Shower) received no answer and hit only their first target. |
| Inventory | `C_STORE_BUY_DEL_BASKET` and `C_STORE_SELL_DEL_BASKET` take the amount from the newest basket lines of that item, as the historical server does. Before this, items could not be removed from a merchant basket. |
| Questing | Kill objectives capped their progress at 1, so 701 kill tasks needing more than one kill could not complete. Each objective now counts up to its required number. |
| Questing | Hunt-and-deliver tasks (`사냥전달Task`, 526 tasks) are supported. Kills of the listed monsters grant the quest item. Once the count is complete, the task waits for the delivery NPC. The GF DataCenter strips the per-monster chance, so `assets/game/quest/hunt_credit.tsv` restores it from publicly available TERA datasheets (571 rows below 100 %). Quests with an unsupported task dropped from 1,501 to 1,101 of 2,591. |

## Remaining gaps

### Questing

Unsupported task kinds, with the number of quests that each kind alone would unlock:

| Task kind | Tasks | Quests unlocked alone | Notes |
| --- | ---: | ---: | --- |
| `반복Task` (repeat) | 317 | 317 | Repeatable quests, mostly dailies |
| `채집Task` (gather with a target count or timer) | 177 | 123 | Only single gathers with no timer are supported |
| `조건Task` (condition) | 162 | 100 | Level, class or item conditions between steps |
| `찔러준아이템전달Task` (deliver a granted item) | 193 | 82 | Only a single item delivered after a work object sample is supported |
| `분기Task` (branch) | 149 | 67 | Choice between task paths |
| `채집완료Task` (gather completion) | 43 | 38 | Multi-node or timed variants |
| `동영상재생Task`, `텔레포트Task`, `PC이동Task` | 209 | 33 | Movie, teleport and move tasks outside the world-content overlay |
| `아이템사용Task`, `사냥Task`, `사냥수집Task` | 125 | 42 | Variants with progress conditions or multiple items |

- `C_SHOW_QUEST_INFO_DIALOG` is not routed. The historical server opens the quest dialog for quests started from items or the guide.
- `C_REQUEST_QUEST_BACKUP_ITEM` is not routed. It re-issues lost quest items.
- `C_ROLLBACK_QUEST` is not routed.

### Combat

- `C_CANCEL_REVIVE` is not routed. It declines a pending revive.
- `C_NOTIFY_LOCATION_IN_REACTION` and `C_UPDATE_REACTION_POS` are not routed. The client reports positions while knocked down or staggered.
- `C_REQUEST_ABNORMALITY_TOOLTIP_VALUE` is not routed. The client asks for buff tooltip values.
- Lock-on accepts any visible player for supportive skills. The historical server also checks the skill's target relation, so an enemy lock-on can refuse a player.
- `Precondition` abnormality redirects (`AddAbnormalityConnectSkill`, such as the Brawler's `20111`) are not implemented.
- Player skill types without dedicated handling include `catchBack`, `capture`, `shortTel`, `drain`, `stone`, `bulldozer`, `transform`, `positionswap` and `inversecapture`. They run through the generic action path.

### Inventory

- Warehouse sorting and moves (`C_WAREHOUSE_AUTO_SORT`, `C_MOVE_WARE_POS`) are not routed.
- `C_EXPAND_INVEN_POCKET` and `C_SET_INVEN_POCKET_GET_FILTER` are not routed.
- Dismantling (`C_RQ_ADD_ITEM_TO_DECOMPOSITION_CONTRACT` and its update and delete requests) is not routed.
- Equipment presets, binding and unbinding, item combining and repair are not routed.

## Next steps

1. Questing: support repeatable quests, condition and branch tasks, and gather tasks with counts.
2. Combat: route revive cancellation and reaction position reports.
3. Inventory: support dismantling and warehouse sorting.
