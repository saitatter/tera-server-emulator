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
        if (amount == 0)
            return 0;

        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        // Stack into existing slot in inventory if no explicit slot is requested
        if (container == ContainerInventory && !preferredSlot.HasValue && enchant == 0)
        {
            using var findCmd = conn.CreateCommand();
            findCmd.CommandText = """
                SELECT db_id, amount FROM inventory_items
                WHERE character_id = $charId AND container = 0 AND item_id = $itemId AND enchant = 0
                ORDER BY slot ASC LIMIT 1;
                """;
            findCmd.Parameters.AddWithValue("$charId", characterId);
            findCmd.Parameters.AddWithValue("$itemId", (long)itemId);
            using var r = findCmd.ExecuteReader();
            if (r.Read())
            {
                long existingDbId = r.GetInt64(0);
                long newAmount = r.GetInt64(1) + amount;
                r.Close();

                using var upd = conn.CreateCommand();
                upd.CommandText = "UPDATE inventory_items SET amount = $amount WHERE db_id = $dbId;";
                upd.Parameters.AddWithValue("$amount", newAmount);
                upd.Parameters.AddWithValue("$dbId", existingDbId);
                upd.ExecuteNonQuery();
                return existingDbId;
            }
        }

        uint targetSlot = preferredSlot ?? FindFirstFreeSlot(conn, characterId, container);

        using var insert = conn.CreateCommand();
        insert.CommandText = """
            INSERT INTO inventory_items (character_id, item_id, container, slot, amount, enchant, soulbound)
            VALUES ($charId, $itemId, $container, $slot, $amount, $enchant, $soulbound);
            SELECT last_insert_rowid();
            """;
        insert.Parameters.AddWithValue("$charId", characterId);
        insert.Parameters.AddWithValue("$itemId", (long)itemId);
        insert.Parameters.AddWithValue("$container", (int)container);
        insert.Parameters.AddWithValue("$slot", (int)targetSlot);
        insert.Parameters.AddWithValue("$amount", (long)amount);
        insert.Parameters.AddWithValue("$enchant", (int)enchant);
        insert.Parameters.AddWithValue("$soulbound", soulbound ? 1 : 0);

        return Convert.ToInt64(insert.ExecuteScalar());
    }

    public bool MoveOrSwap(int characterId, uint fromContainer, uint fromSlot, uint toContainer, uint toSlot)
    {
        if (fromContainer == toContainer && fromSlot == toSlot)
            return true;

        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var tx = conn.BeginTransaction();

        var src = GetBySlotInternal(conn, tx, characterId, fromContainer, fromSlot);
        if (src is null)
            return false;

        var dst = GetBySlotInternal(conn, tx, characterId, toContainer, toSlot);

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

    public bool ConsumeOrDelete(int characterId, uint container, uint slot, uint amount)
    {
        if (amount == 0)
            return false;

        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        var existing = GetBySlotInternal(conn, null, characterId, container, slot);
        if (existing is null)
            return false;

        using var cmd = conn.CreateCommand();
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

        return cmd.ExecuteNonQuery() > 0;
    }

    public void EnsureStarterItems(int characterId)
    {
        if (GetByCharacter(characterId).Count > 0)
            return;

        // Starter consumables: Health Potion (6550), Mana Potion (6552), Campfire (600)
        AddItem(characterId, itemId: 6550, amount: 10, container: ContainerInventory, preferredSlot: 0);
        AddItem(characterId, itemId: 6552, amount: 10, container: ContainerInventory, preferredSlot: 1);
        AddItem(characterId, itemId: 600, amount: 5, container: ContainerInventory, preferredSlot: 2);
    }

    private static uint FindFirstFreeSlot(SqliteConnection conn, int characterId, uint container)
    {
        var used = new HashSet<uint>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT slot FROM inventory_items WHERE character_id = $charId AND container = $container;";
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$container", (int)container);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            used.Add((uint)r.GetInt32(0));

        for (uint slot = 0; slot < MaxInventorySlots; slot++)
        {
            if (!used.Contains(slot))
                return slot;
        }

        return MaxInventorySlots;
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
