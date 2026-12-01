// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Data.Sqlite;

namespace Tera.Database;

/// <summary>
/// SQLite-backed character inventory and equipment store.
/// </summary>
public sealed class SqliteInventoryStore : IInventoryStore
{
    public const uint ContainerInventory = 0;
    public const uint ContainerEquipment = 14;
    public const uint MaxInventorySlots = 72;
    public const uint MaxEquipmentSlots = 24;

    private readonly string _connectionString;

    public SqliteInventoryStore(string databasePath)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();

        EnsureSchema();
    }

    private void EnsureSchema()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS inventory_items (
                db_id INTEGER PRIMARY KEY AUTOINCREMENT,
                character_id INTEGER NOT NULL,
                item_id INTEGER NOT NULL,
                container INTEGER NOT NULL DEFAULT 0,
                slot INTEGER NOT NULL,
                amount INTEGER NOT NULL DEFAULT 1,
                enchant INTEGER NOT NULL DEFAULT 0,
                soulbound INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_inventory_char ON inventory_items(character_id, container, slot);
            CREATE TABLE IF NOT EXISTS inventory_seeded (character_id INTEGER PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS equipment_seeded (character_id INTEGER PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS character_learned_skills (
                character_id INTEGER NOT NULL,
                skill_id INTEGER NOT NULL,
                PRIMARY KEY (character_id, skill_id)
            );
            CREATE TABLE IF NOT EXISTS character_client_settings (
                character_id INTEGER PRIMARY KEY,
                settings_blob BLOB NOT NULL
            );
            CREATE TABLE IF NOT EXISTS account_client_settings (
                account_name TEXT PRIMARY KEY,
                settings_blob BLOB NOT NULL
            );
            CREATE TABLE IF NOT EXISTS character_active_crests (
                character_id INTEGER NOT NULL,
                crest_id INTEGER NOT NULL,
                PRIMARY KEY (character_id, crest_id)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<InventoryItemRecord> GetByCharacter(int characterId, uint? container = null)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        if (container.HasValue)
        {
            cmd.CommandText = """
                SELECT db_id, character_id, item_id, container, slot, amount, enchant, soulbound
                FROM inventory_items
                WHERE character_id = $charId AND container = $container
                ORDER BY slot ASC;
                """;
            cmd.Parameters.AddWithValue("$container", (int)container.Value);
        }
        else
        {
            cmd.CommandText = """
                SELECT db_id, character_id, item_id, container, slot, amount, enchant, soulbound
                FROM inventory_items
                WHERE character_id = $charId
                ORDER BY container ASC, slot ASC;
                """;
        }
        cmd.Parameters.AddWithValue("$charId", characterId);

        var items = new List<InventoryItemRecord>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            items.Add(ReadRecord(r));
        return items;
    }

    public InventoryItemRecord? GetBySlot(int characterId, uint container, uint slot)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT db_id, character_id, item_id, container, slot, amount, enchant, soulbound
            FROM inventory_items
            WHERE character_id = $charId AND container = $container AND slot = $slot
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$container", (int)container);
        cmd.Parameters.AddWithValue("$slot", (int)slot);

        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadRecord(r) : null;
    }

    public InventoryItemRecord? GetByDbId(int characterId, long dbId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT db_id, character_id, item_id, container, slot, amount, enchant, soulbound
            FROM inventory_items
            WHERE character_id = $charId AND db_id = $dbId
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$dbId", dbId);

        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadRecord(r) : null;
    }

    public long AddItem(int characterId, uint itemId, uint amount, uint container = 0, uint? preferredSlot = null, uint enchant = 0, bool soulbound = false)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var tx = conn.BeginTransaction();
        long id = AddItem(conn, tx, characterId, itemId, amount, container, preferredSlot, enchant, soulbound);
        if (id > 0)
            tx.Commit();
        return id;
    }

    private static long AddItem(SqliteConnection conn, SqliteTransaction tx, int characterId, uint itemId, uint amount,
        uint container = ContainerInventory, uint? preferredSlot = null, uint enchant = 0, bool soulbound = false)
    {
        uint capacity = GetCapacity(container);
        if (amount is 0 or > int.MaxValue || capacity == 0 || preferredSlot >= capacity)
            return 0;

        // Stack into existing slot in inventory if no explicit slot is requested
        if (container == ContainerInventory && !preferredSlot.HasValue && enchant == 0)
        {
            using var findCmd = conn.CreateCommand();
            findCmd.Transaction = tx;
            findCmd.CommandText = """
                SELECT db_id, amount FROM inventory_items
                WHERE character_id = $charId AND container = 0 AND item_id = $itemId AND enchant = 0
                    AND soulbound = $soulbound AND amount <= $room
                ORDER BY slot ASC LIMIT 1;
                """;
            findCmd.Parameters.AddWithValue("$charId", characterId);
            findCmd.Parameters.AddWithValue("$itemId", (long)itemId);
            findCmd.Parameters.AddWithValue("$soulbound", soulbound ? 1 : 0);
            findCmd.Parameters.AddWithValue("$room", int.MaxValue - (long)amount);
            using var r = findCmd.ExecuteReader();
            if (r.Read())
            {
                long existingDbId = r.GetInt64(0);
                long newAmount = r.GetInt64(1) + amount;
                r.Close();

                using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = "UPDATE inventory_items SET amount = $amount WHERE db_id = $dbId;";
                upd.Parameters.AddWithValue("$amount", newAmount);
                upd.Parameters.AddWithValue("$dbId", existingDbId);
                upd.ExecuteNonQuery();
                return existingDbId;
            }
        }

        uint? targetSlot = preferredSlot ?? FindFirstFreeSlot(conn, tx, characterId, container, capacity);
        if (targetSlot is null || (preferredSlot.HasValue && GetBySlotInternal(conn, tx, characterId, container, targetSlot.Value) is not null))
            return 0;

        using var insert = conn.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO inventory_items (character_id, item_id, container, slot, amount, enchant, soulbound)
            VALUES ($charId, $itemId, $container, $slot, $amount, $enchant, $soulbound);
            SELECT last_insert_rowid();
            """;
        insert.Parameters.AddWithValue("$charId", characterId);
        insert.Parameters.AddWithValue("$itemId", (long)itemId);
        insert.Parameters.AddWithValue("$container", (int)container);
        insert.Parameters.AddWithValue("$slot", (int)targetSlot.Value);
        insert.Parameters.AddWithValue("$amount", (long)amount);
        insert.Parameters.AddWithValue("$enchant", (int)enchant);
        insert.Parameters.AddWithValue("$soulbound", soulbound ? 1 : 0);

        return Convert.ToInt64(insert.ExecuteScalar());
    }

    internal static bool ApplyQuestItems(SqliteConnection conn, SqliteTransaction tx, int characterId,
        IReadOnlyList<QuestInventoryChange> changes)
    {
        foreach (var change in changes)
        {
            if (change.Amount > 0 && !change.RestoreMissing)
            {
                if (AddItem(conn, tx, characterId, change.ItemId, (uint)change.Amount) == 0)
                    return false;
                continue;
            }

            var stacks = new List<(long Id, int Amount)>();
            using (var find = conn.CreateCommand())
            {
                find.Transaction = tx;
                find.CommandText = """
                    SELECT db_id, amount FROM inventory_items
                    WHERE character_id = $character AND container = $container AND item_id = $item
                    ORDER BY slot;
                    """;
                find.Parameters.AddWithValue("$character", characterId);
                find.Parameters.AddWithValue("$container", (long)ContainerInventory);
                find.Parameters.AddWithValue("$item", (long)change.ItemId);
                using var rows = find.ExecuteReader();
                while (rows.Read())
                    stacks.Add((rows.GetInt64(0), rows.GetInt32(1)));
            }

            if (change.RestoreMissing)
            {
                long missing = change.Amount - stacks.Sum(stack => (long)stack.Amount);
                if (missing > 0 && AddItem(conn, tx, characterId, change.ItemId, (uint)missing) == 0)
                    return false;
                continue;
            }

            int remaining = -change.Amount;
            foreach (var stack in stacks)
            {
                if (remaining == 0)
                    break;
                int taken = Math.Min(remaining, stack.Amount);
                using var remove = conn.CreateCommand();
                remove.Transaction = tx;
                remove.CommandText = taken == stack.Amount
                    ? "DELETE FROM inventory_items WHERE db_id = $id;"
                    : "UPDATE inventory_items SET amount = amount - $taken WHERE db_id = $id;";
                remove.Parameters.AddWithValue("$id", stack.Id);
                if (taken != stack.Amount)
                    remove.Parameters.AddWithValue("$taken", taken);
                remove.ExecuteNonQuery();
                remaining -= taken;
            }
            if (remaining != 0)
                return false;
        }

        return true;
    }

    public bool MoveOrSwap(int characterId, uint fromContainer, uint fromSlot, uint toContainer, uint toSlot, bool allowSwap = true)
    {
        if (fromSlot >= GetCapacity(fromContainer) || toSlot >= GetCapacity(toContainer))
            return false;

        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var tx = conn.BeginTransaction();

        var src = GetBySlotInternal(conn, tx, characterId, fromContainer, fromSlot);
        if (src is null)
            return false;
        if (fromContainer == toContainer && fromSlot == toSlot)
            return true;

        var dst = GetBySlotInternal(conn, tx, characterId, toContainer, toSlot);
        if (dst is not null && !allowSwap)
            return false;

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE inventory_items SET container = $c, slot = $s WHERE db_id = $id;";
            cmd.Parameters.AddWithValue("$c", (int)toContainer);
            cmd.Parameters.AddWithValue("$s", (int)toSlot);
            cmd.Parameters.AddWithValue("$id", src.DbId);
            cmd.ExecuteNonQuery();
        }

        if (dst is not null)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE inventory_items SET container = $c, slot = $s WHERE db_id = $id;";
            cmd.Parameters.AddWithValue("$c", (int)fromContainer);
            cmd.Parameters.AddWithValue("$s", (int)fromSlot);
            cmd.Parameters.AddWithValue("$id", dst.DbId);
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
        return true;
    }

    public bool ApplyInventoryOrder(int characterId, IReadOnlyDictionary<long, uint> slots)
    {
        if (slots.Count == 0 || slots.Values.Any(slot => slot >= MaxInventorySlots)
            || slots.Values.Distinct().Count() != slots.Count)
            return false;

        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var tx = conn.BeginTransaction();
        using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$character", characterId);
        command.Parameters.AddWithValue("$container", (long)ContainerInventory);
        command.CommandText = "SELECT db_id, slot FROM inventory_items WHERE character_id = $character AND container = $container;";
        var existing = new Dictionary<long, uint>();
        using (var rows = command.ExecuteReader())
            while (rows.Read())
                existing.Add(rows.GetInt64(0), (uint)rows.GetInt32(1));

        if (slots.Keys.Any(id => !existing.ContainsKey(id))
            || existing.Where(item => !slots.ContainsKey(item.Key)).Any(item => slots.Values.Contains(item.Value)))
            return false;

        command.CommandText = "UPDATE inventory_items SET slot = $slot WHERE db_id = $item AND character_id = $character AND container = $container;";
        var itemParam = command.Parameters.Add("$item", SqliteType.Integer);
        var slotParam = command.Parameters.Add("$slot", SqliteType.Integer);
        foreach (var (item, slot) in slots)
        {
            itemParam.Value = item;
            slotParam.Value = (long)slot;
            command.ExecuteNonQuery();
        }
        tx.Commit();
        return true;
    }

    public bool ConsumeOrDelete(int characterId, uint container, uint slot, uint amount)
    {
        if (amount == 0)
            return false;

        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var tx = conn.BeginTransaction();

        var existing = GetBySlotInternal(conn, tx, characterId, container, slot);
        if (existing is null)
            return false;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        if (amount >= existing.Amount)
        {
            cmd.CommandText = "DELETE FROM inventory_items WHERE db_id = $id;";
            cmd.Parameters.AddWithValue("$id", existing.DbId);
        }
        else
        {
            cmd.CommandText = "UPDATE inventory_items SET amount = $amount WHERE db_id = $id;";
            cmd.Parameters.AddWithValue("$amount", (long)(existing.Amount - amount));
            cmd.Parameters.AddWithValue("$id", existing.DbId);
        }

        bool changed = cmd.ExecuteNonQuery() > 0;
        tx.Commit();
        return changed;
    }

    public void EnsureStarterItems(int characterId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            WITH starter(item_id, slot, amount) AS (VALUES (6550, 0, 10), (6552, 1, 10))
            INSERT INTO inventory_items (character_id, item_id, container, slot, amount)
            SELECT $charId, item_id, 0, slot, amount FROM starter
            WHERE NOT EXISTS (SELECT 1 FROM inventory_seeded WHERE character_id = $charId)
              AND NOT EXISTS (SELECT 1 FROM inventory_items WHERE character_id = $charId AND container = 0);
            INSERT OR IGNORE INTO inventory_seeded (character_id) VALUES ($charId);
            """;
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public void EnsureStarterEquipment(int characterId, int characterClass)
    {
        var (weapon, body, gloves, boots) = characterClass switch
        {
            0 => (10001u, 15004u, 15005u, 15006u), // Warrior
            1 => (10002u, 15001u, 15002u, 15003u), // Lancer
            2 => (10003u, 15004u, 15005u, 15006u), // Slayer
            3 => (10004u, 15001u, 15002u, 15003u), // Berserker
            4 => (10005u, 15007u, 15008u, 15009u), // Sorcerer
            5 => (10006u, 15004u, 15005u, 15006u), // Archer
            6 => (10007u, 15007u, 15008u, 15009u), // Priest
            7 => (10008u, 15007u, 15008u, 15009u), // Mystic
            8 => (80396u, 80397u, 80398u, 80399u), // Reaper
            9 => (55005u, 15001u, 15002u, 15003u), // Gunner
            10 => (82005u, 15001u, 15002u, 15003u), // Brawler
            11 => (58171u, 15007u, 15008u, 15009u), // Ninja
            12 => (59053u, 15004u, 15005u, 15006u), // Valkyrie (Glaiver)
            _ => (10001u, 15004u, 15005u, 15006u)
        };

        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            WITH gear(item_id, slot) AS (VALUES ($w, 1), ($b, 3), ($g, 4), ($f, 5))
            INSERT INTO inventory_items (character_id, item_id, container, slot, amount, soulbound)
            SELECT $charId, item_id, 14, slot, 1, 1 FROM gear
            WHERE NOT EXISTS (SELECT 1 FROM equipment_seeded WHERE character_id = $charId)
              AND NOT EXISTS (SELECT 1 FROM inventory_items WHERE character_id = $charId AND container = 14);
            INSERT OR IGNORE INTO equipment_seeded (character_id) VALUES ($charId);
            """;
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$w", (long)weapon);
        cmd.Parameters.AddWithValue("$b", (long)body);
        cmd.Parameters.AddWithValue("$g", (long)gloves);
        cmd.Parameters.AddWithValue("$f", (long)boots);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public bool LearnSkill(int characterId, uint skillId)
    {
        if (skillId == 0)
            return false;
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO character_learned_skills (character_id, skill_id) VALUES ($charId, $skillId);";
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$skillId", (long)skillId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public IReadOnlyList<uint> GetLearnedSkills(int characterId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT skill_id FROM character_learned_skills WHERE character_id = $charId ORDER BY skill_id ASC;";
        cmd.Parameters.AddWithValue("$charId", characterId);
        var list = new List<uint>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add((uint)r.GetInt64(0));
        return list;
    }

    public void SaveUserSettings(int characterId, byte[] data)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO character_client_settings (character_id, settings_blob)
            VALUES ($charId, $blob)
            ON CONFLICT(character_id) DO UPDATE SET settings_blob = excluded.settings_blob;
            """;
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$blob", data);
        cmd.ExecuteNonQuery();
    }

    public byte[]? GetUserSettings(int characterId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT settings_blob FROM character_client_settings WHERE character_id = $charId;";
        cmd.Parameters.AddWithValue("$charId", characterId);
        return cmd.ExecuteScalar() as byte[];
    }

    public void SaveAccountSettings(string accountName, byte[] data)
    {
        if (string.IsNullOrWhiteSpace(accountName))
            return;
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO account_client_settings (account_name, settings_blob)
            VALUES ($acc, $blob)
            ON CONFLICT(account_name) DO UPDATE SET settings_blob = excluded.settings_blob;
            """;
        cmd.Parameters.AddWithValue("$acc", accountName);
        cmd.Parameters.AddWithValue("$blob", data);
        cmd.ExecuteNonQuery();
    }

    public byte[]? GetAccountSettings(string accountName)
    {
        if (string.IsNullOrWhiteSpace(accountName))
            return null;
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT settings_blob FROM account_client_settings WHERE account_name = $acc;";
        cmd.Parameters.AddWithValue("$acc", accountName);
        return cmd.ExecuteScalar() as byte[];
    }

    public IReadOnlyList<int> GetActiveCrests(int characterId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT crest_id FROM character_active_crests WHERE character_id = $charId ORDER BY crest_id ASC;";
        cmd.Parameters.AddWithValue("$charId", characterId);
        var list = new List<int>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(r.GetInt32(0));
        return list;
    }

    public void SetCrestActive(int characterId, int crestId, bool enabled)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = enabled
            ? "INSERT OR IGNORE INTO character_active_crests (character_id, crest_id) VALUES ($charId, $crestId);"
            : "DELETE FROM character_active_crests WHERE character_id = $charId AND crest_id = $crestId;";
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$crestId", crestId);
        cmd.ExecuteNonQuery();
    }

    public void ReplaceActiveCrests(int characterId, IEnumerable<int> crestIds)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var tx = conn.BeginTransaction();
        using (var clear = conn.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "DELETE FROM character_active_crests WHERE character_id = $charId;";
            clear.Parameters.AddWithValue("$charId", characterId);
            clear.ExecuteNonQuery();
        }
        foreach (int crestId in crestIds.Distinct())
        {
            if (crestId <= 0)
                continue;
            using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT OR IGNORE INTO character_active_crests (character_id, crest_id) VALUES ($charId, $crestId);";
            insert.Parameters.AddWithValue("$charId", characterId);
            insert.Parameters.AddWithValue("$crestId", crestId);
            insert.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static uint GetCapacity(uint container) => container switch
    {
        ContainerInventory => MaxInventorySlots,
        ContainerEquipment => MaxEquipmentSlots,
        _ => 0
    };

    private static uint? FindFirstFreeSlot(SqliteConnection conn, SqliteTransaction tx, int characterId, uint container, uint capacity)
    {
        var used = new HashSet<uint>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT slot FROM inventory_items WHERE character_id = $charId AND container = $container;";
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$container", (int)container);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            used.Add((uint)r.GetInt32(0));

        for (uint slot = 0; slot < capacity; slot++)
        {
            if (!used.Contains(slot))
                return slot;
        }

        return null;
    }

    private static InventoryItemRecord? GetBySlotInternal(
        SqliteConnection conn,
        SqliteTransaction? tx,
        int characterId,
        uint container,
        uint slot)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT db_id, character_id, item_id, container, slot, amount, enchant, soulbound
            FROM inventory_items
            WHERE character_id = $charId AND container = $container AND slot = $slot
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$container", (int)container);
        cmd.Parameters.AddWithValue("$slot", (int)slot);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadRecord(r) : null;
    }

    private static InventoryItemRecord ReadRecord(SqliteDataReader r) => new()
    {
        DbId = r.GetInt64(0),
        CharacterId = r.GetInt32(1),
        ItemId = (uint)r.GetInt64(2),
        Container = (uint)r.GetInt32(3),
        Slot = (uint)r.GetInt32(4),
        Amount = (uint)r.GetInt64(5),
        Enchant = (uint)r.GetInt32(6),
        Soulbound = r.GetInt32(7) != 0
    };
}
