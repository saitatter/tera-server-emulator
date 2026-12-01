// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Data.Sqlite;

namespace Tera.Database;

public sealed record BrokerListing(long Id, int Seller, uint ItemId, uint Amount, long Price);

public sealed partial class SqliteInventoryStore
{
    public IReadOnlyList<BrokerListing> GetBrokerListings(uint? itemId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, seller, item_id, amount, price FROM broker_listings
            WHERE $item IS NULL OR item_id = $item ORDER BY id DESC LIMIT 20;
            """;
        cmd.Parameters.AddWithValue("$item", itemId is { } id ? (long)id : DBNull.Value);
        using var reader = cmd.ExecuteReader();
        var result = new List<BrokerListing>();
        while (reader.Read())
            result.Add(ReadListing(reader));
        return result;
    }

    public long? ListBrokerItem(int seller, InventoryItemRecord item, uint amount, long price)
    {
        if (price <= 0)
            return null;
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        if (!RemoveTradeableStack(conn, tx, seller, item, amount))
            return null;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO broker_listings (seller, item_id, amount, price) VALUES ($seller, $item, $amount, $price) RETURNING id;";
        cmd.Parameters.AddWithValue("$seller", seller);
        cmd.Parameters.AddWithValue("$item", item.ItemId);
        cmd.Parameters.AddWithValue("$amount", amount);
        cmd.Parameters.AddWithValue("$price", price);
        if (cmd.ExecuteScalar() is not long id)
            return null;
        tx.Commit();
        return id;
    }

    public long? BuyBrokerListing(int buyer, long listingId)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        var listing = TakeListing(conn, tx, listingId);
        if (listing is null || listing.Seller == buyer)
            return null;
        long? balance = ChangeBalance(conn, tx, buyer, -listing.Price);
        if (balance is null || AddItem(conn, tx, buyer, listing.ItemId, listing.Amount) == 0)
            return null;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO broker_proceeds (seller, amount) VALUES ($seller, $price)
            ON CONFLICT (seller) DO UPDATE SET amount = amount + $price WHERE amount <= $limit;
            """;
        cmd.Parameters.AddWithValue("$seller", listing.Seller);
        cmd.Parameters.AddWithValue("$price", listing.Price);
        cmd.Parameters.AddWithValue("$limit", long.MaxValue - listing.Price);
        if (cmd.ExecuteNonQuery() != 1)
            return null;
        tx.Commit();
        return balance;
    }

    public bool CancelBrokerListing(int seller, long listingId)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        var listing = TakeListing(conn, tx, listingId);
        if (listing is null || listing.Seller != seller || AddItem(conn, tx, seller, listing.ItemId, listing.Amount) == 0)
            return false;
        tx.Commit();
        return true;
    }

    public long? CollectBrokerProceeds(int seller)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM broker_proceeds WHERE seller = $seller RETURNING amount;";
        cmd.Parameters.AddWithValue("$seller", seller);
        if (cmd.ExecuteScalar() is not long amount || ChangeBalance(conn, tx, seller, amount) is not { } balance)
            return null;
        tx.Commit();
        return balance;
    }

    private static BrokerListing? TakeListing(SqliteConnection conn, SqliteTransaction tx, long id)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM broker_listings WHERE id = $id RETURNING id, seller, item_id, amount, price;";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadListing(reader) : null;
    }

    private static BrokerListing ReadListing(SqliteDataReader reader) =>
        new(reader.GetInt64(0), reader.GetInt32(1), (uint)reader.GetInt64(2), (uint)reader.GetInt64(3), reader.GetInt64(4));
}
