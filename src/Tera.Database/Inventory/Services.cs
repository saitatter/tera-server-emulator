// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Data.Sqlite;

namespace Tera.Database;

public sealed partial class SqliteInventoryStore
{
    public const uint ContainerVault = 100;

    public IReadOnlyDictionary<int, long> GetGatheringCooldowns(int characterId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT node_id, ready_at FROM character_gathering WHERE character_id = $id;";
        cmd.Parameters.AddWithValue("$id", characterId);
        using var rows = cmd.ExecuteReader();
        var result = new Dictionary<int, long>();
        while (rows.Read())
            result[rows.GetInt32(0)] = rows.GetInt64(1);
        return result;
    }

    public bool Harvest(int characterId, int nodeId, uint itemId, uint quantity, int respawnMs)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO character_gathering (character_id, node_id, ready_at) VALUES ($id, $node, $ready)
            ON CONFLICT (character_id, node_id) DO UPDATE SET ready_at = $ready WHERE ready_at <= $now;
            """;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        cmd.Parameters.AddWithValue("$id", characterId);
        cmd.Parameters.AddWithValue("$node", nodeId);
        cmd.Parameters.AddWithValue("$ready", now + respawnMs);
        cmd.Parameters.AddWithValue("$now", now);
        if (cmd.ExecuteNonQuery() != 1 || AddItem(conn, tx, characterId, itemId, quantity) == 0)
            return false;
        tx.Commit();
        return true;
    }

    public IReadOnlyList<uint> GetCompanions(int characterId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT item_id FROM character_companions WHERE character_id = $character ORDER BY item_id;";
        cmd.Parameters.AddWithValue("$character", characterId);
        using var rows = cmd.ExecuteReader();
        var result = new List<uint>();
        while (rows.Read())
            result.Add((uint)rows.GetInt64(0));
        return result;
    }

    public bool RegisterCompanion(int characterId, uint itemId)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO character_companions (character_id, item_id) VALUES ($character, $item);";
        cmd.Parameters.AddWithValue("$character", characterId);
        cmd.Parameters.AddWithValue("$item", itemId);
        if (cmd.ExecuteNonQuery() != 1 || !ApplyQuestItems(conn, tx, characterId, [new(itemId, -1)]))
            return false;
        tx.Commit();
        return true;
    }

    public long? Exchange(int characterId, IReadOnlyList<QuestInventoryChange> changes, long moneyDelta)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        long? balance = ChangeBalance(conn, tx, characterId, moneyDelta);
        if (balance is null || !ApplyQuestItems(conn, tx, characterId, changes))
            return null;
        tx.Commit();
        return balance;
    }

    public long? Sell(int characterId, InventoryItemRecord item, uint amount, long proceeds)
    {
        if (amount == 0 || proceeds <= 0)
            return null;
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        if (!RemoveTradeableStack(conn, tx, characterId, item, amount))
            return null;
        long? balance = ChangeBalance(conn, tx, characterId, proceeds);
        if (balance is null)
            return null;
        tx.Commit();
        return balance;
    }

    private static bool RemoveTradeableStack(SqliteConnection conn, SqliteTransaction tx, int characterId,
        InventoryItemRecord item, uint amount)
    {
        var current = GetBySlotInternal(conn, tx, characterId, ContainerInventory, item.Slot);
        if (current is null || current.DbId != item.DbId || current.ItemId != item.ItemId || amount == 0
            || current.Amount < amount || current.Soulbound || current.Enchant != 0)
            return false;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = current.Amount == amount
            ? "DELETE FROM inventory_items WHERE db_id = $id;"
            : "UPDATE inventory_items SET amount = amount - $amount WHERE db_id = $id;";
        cmd.Parameters.AddWithValue("$amount", amount);
        cmd.Parameters.AddWithValue("$id", current.DbId);
        return cmd.ExecuteNonQuery() == 1;
    }

    public long? Upgrade(int characterId, InventoryItemRecord item, QuestInventoryChange material, long cost)
    {
        if (cost < 0 || material.Amount >= 0 || item.ItemId == material.ItemId)
            return null;
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        var current = GetBySlotInternal(conn, tx, characterId, item.Container, item.Slot);
        if (current is null || current.DbId != item.DbId || current.ItemId != item.ItemId
            || current.Enchant != item.Enchant || current.Amount != 1)
            return null;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE inventory_items SET enchant = enchant + 1 WHERE db_id = $id;";
        cmd.Parameters.AddWithValue("$id", item.DbId);
        long? balance = ChangeBalance(conn, tx, characterId, -cost);
        if (balance is null || !ApplyQuestItems(conn, tx, characterId, [material]) || cmd.ExecuteNonQuery() != 1)
            return null;
        tx.Commit();
        return balance;
    }

    private static long? ChangeBalance(SqliteConnection conn, SqliteTransaction tx, int characterId, long delta)
    {
        if (delta == long.MinValue)
            return null;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE characters SET money = money + $delta
            WHERE id = $id AND money >= $minimum AND money <= $maximum
            RETURNING money;
            """;
        cmd.Parameters.AddWithValue("$id", characterId);
        cmd.Parameters.AddWithValue("$delta", delta);
        cmd.Parameters.AddWithValue("$minimum", delta < 0 ? -delta : 0L);
        cmd.Parameters.AddWithValue("$maximum", delta > 0 ? long.MaxValue - delta : long.MaxValue);
        return cmd.ExecuteScalar() is long balance ? balance : null;
    }
}
