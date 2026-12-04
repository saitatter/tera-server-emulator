// SPDX-License-Identifier: AGPL-3.0-only
//! The TERA server switches and GM commands shown by the launcher.

use emu_launcher_core::{
    gm::{Delivery, GmCommand, GmParam},
    options::{OptionCategory, OptionKind, OptionSpec},
};

fn category(id: &str, title: &str) -> OptionCategory {
    OptionCategory {
        id: id.into(),
        title: title.into(),
    }
}

pub fn option_categories() -> Vec<OptionCategory> {
    vec![
        category("world", "World & Network (Server)"),
        category("test", "Desktop Test Switches (Server)"),
        category("diagnostic", "Diagnostics & Traces (Server)"),
        category("data", "Data Paths (Server)"),
    ]
}

/// Environment switches read by `tera-server`. The launcher passes them when
/// it starts the local server.
pub fn server_options() -> Vec<OptionSpec> {
    vec![
        OptionSpec::text(
            "TERA_SOLO_ZONES",
            "world",
            "Solo zones",
            "Comma-separated zone IDs where each player sees only their own actors and local chat.",
            "9828",
        ),
        OptionSpec::text(
            "TERA_BIND_ADDRESS",
            "world",
            "Bind address",
            "Address the game port listens on. Use 0.0.0.0 for LAN play; the default is 127.0.0.1.",
            "127.0.0.1",
        ),
        OptionSpec::text(
            "TERA_SERVER_NAME",
            "world",
            "Server name",
            "Name reported by the status endpoint.",
            "TeraEmu-115.02",
        ),
        OptionSpec::new(
            "TERA_BOSS_GAUGE_STACK_TEST",
            "test",
            "Boss gauge stack marker",
            "Sends the candidate S_BOSS_GAGE_STACK_INFO reply with this stack value. 0 disables it.",
            OptionKind::Number {
                default: 0.0,
                min: 0.0,
                max: 99.0,
                integer: true,
                presets: vec![0.0, 10.0],
            },
        ),
        OptionSpec::toggle(
            "TERA_NATIVE_ITEM_MIX_TEST",
            "test",
            "Native item mixing (contract 33)",
            "Routes mix items such as Needle and Thread through the candidate merge contract.",
            false,
        ),
        OptionSpec::toggle(
            "TERA_NPC_IMPACT_DEADLINES",
            "test",
            "NPC impact deadline scheduler",
            "Resolves authored NPC skill impacts on their own deadlines instead of the simulation tick.",
            false,
        ),
        OptionSpec::text(
            "TERA_DEBUG_PASSIVE_NPCS",
            "test",
            "Passive NPCs",
            "Comma-separated hunting zone:template keys that never enter combat, for example 828:5000.",
            "828:5000",
        ),
        OptionSpec::toggle(
            "TERA_TRACE_WORK_TRAVEL",
            "diagnostic",
            "Work-object travel trace",
            "Logs a [WorkTravel] line with the interval between a departure script and the topology load.",
            false,
        ),
        OptionSpec::text(
            "TERA_PACKET_TRACE_PATH",
            "diagnostic",
            "Packet trace file",
            "Writes decoded packets to this file.",
            "data/packets.jsonl",
        ),
        OptionSpec::text(
            "TERA_TIMING_TRACE_PATH",
            "diagnostic",
            "Timing trace file",
            "Writes handler timing samples to this file.",
            "data/timing.json",
        ),
        OptionSpec::text(
            "TERA_PROFILE_PATH",
            "diagnostic",
            "Profiler report",
            "Enables named-scope profiling and writes the report to this file.",
            "data/profile.txt",
        ),
        OptionSpec::text(
            "TERA_DB_PATH",
            "data",
            "Database",
            "SQLite database path. The default is data/tera.db.",
            "data/tera.db",
        ),
        OptionSpec::text(
            "TERA_GAME_DATA_PATH",
            "data",
            "Runtime catalog",
            "Catalog built from the client DataCenter. The default is data/game_data.",
            "data/game_data",
        ),
        OptionSpec::text(
            "TERA_WORLD_CONTENT_PATH",
            "data",
            "World content overlay",
            "Replaces config/world_content.json and data/world_content.local.json.",
            "data/world_content.local.json",
        ),
        OptionSpec::text(
            "TERA_GAMEPLAY_RULES_PATH",
            "data",
            "Gameplay rules",
            "Extra gameplay rules loaded after the catalog.",
            "",
        ),
    ]
}

/// Commands the server accepts from the GM bridge (`Remote`) or from the
/// in-game chat only (`Chat`).
pub fn gm_commands() -> Vec<GmCommand> {
    vec![
        GmCommand::new(
            "!announce",
            "Server",
            "Broadcast a [GM] system message to every online player.",
            Delivery::Remote,
        )
        .param(GmParam::text(
            "message",
            "Text of the announcement.",
            "Welcome to TeraEmu!",
        )),
        GmCommand::new(
            "!gold",
            "Items",
            "Add copper to the target's inventory.",
            Delivery::Remote,
        )
        .param(GmParam::integer(
            "amount",
            "1 gold = 10,000 copper.",
            1,
            2_000_000_000,
            "100000",
        )),
        GmCommand::new(
            "!item",
            "Items",
            "Put an item in the target's inventory.",
            Delivery::Remote,
        )
        .param(GmParam::integer(
            "item_id",
            "Item template ID, for example 6552 (Minor Recovery Potable).",
            1,
            999_999_999,
            "6552",
        ))
        .param(GmParam::integer("amount", "Stack size.", 1, 9_999, "5").optional()),
        GmCommand::new(
            "!mail",
            "Items",
            "Send a parcel with an optional item and money to the target's mailbox.",
            Delivery::Remote,
        )
        .param(GmParam::integer("item_id", "0 sends no item.", 0, 999_999_999, "6552").optional())
        .param(GmParam::integer("amount", "Item count.", 1, 9_999, "5").optional())
        .param(
            GmParam::integer(
                "money",
                "Copper attached to the parcel.",
                0,
                2_000_000_000,
                "1000",
            )
            .optional(),
        ),
        GmCommand::new(
            "!mount",
            "Character",
            "Summon a mount by ID, or dismount with 0.",
            Delivery::Chat,
        )
        .param(GmParam::integer(
            "mount_id",
            "0 dismounts.",
            0,
            999_999,
            "214",
        )),
        GmCommand::new(
            "!buff",
            "Character",
            "Apply an abnormality to yourself.",
            Delivery::Chat,
        )
        .param(GmParam::integer(
            "abnormality_id",
            "Abnormality template ID.",
            1,
            999_999_999,
            "98270001",
        ))
        .param(
            GmParam::integer(
                "duration_ms",
                "50 ms to one hour; 10 s when empty.",
                50,
                3_600_000,
                "120000",
            )
            .optional(),
        ),
        GmCommand::new(
            "!companion",
            "Character",
            "Summon a companion item, list them, or dismiss with 0.",
            Delivery::Chat,
        )
        .param(
            GmParam::integer(
                "item_id",
                "0 dismisses; empty lists the options.",
                0,
                999_999_999,
                "",
            )
            .optional(),
        ),
        GmCommand::new(
            "!passive",
            "Debug",
            "Toggle combat for one NPC template while testing.",
            Delivery::Chat,
        )
        .param(GmParam::text(
            "npc",
            "hunting zone:template, for example 828:5000.",
            "828:5000",
        )),
    ]
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashSet;

    #[test]
    fn catalog_is_consistent() {
        let categories: HashSet<_> = option_categories().into_iter().map(|c| c.id).collect();
        let options = server_options();
        assert!(options.iter().all(|o| categories.contains(&o.category)));
        assert!(options.iter().all(|o| o.key.starts_with("TERA_")));
        let names: HashSet<_> = gm_commands().into_iter().map(|c| c.name).collect();
        assert_eq!(names.len(), gm_commands().len());
        assert_eq!(gm_commands()[2].compose(&[]), "!item 6552");
    }
}
