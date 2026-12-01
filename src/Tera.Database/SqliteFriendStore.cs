// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Data.Sqlite;

namespace Tera.Database;

/// <summary>
/// SQLite-backed friend list persistence store.
/// </summary>
public sealed class SqliteFriendStore : IFriendStore
{
    private readonly string _connectionString;

    public SqliteFriendStore(string databasePath)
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
            CREATE TABLE IF NOT EXISTS character_friends (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                character_id INTEGER NOT NULL,
                friend_name TEXT NOT NULL COLLATE NOCASE,
                UNIQUE(character_id, friend_name)
            );
            CREATE INDEX IF NOT EXISTS idx_friends_char ON character_friends(character_id);
            CREATE TABLE IF NOT EXISTS character_blocked_users (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                character_id INTEGER NOT NULL,
                blocked_name TEXT NOT NULL COLLATE NOCASE,
                UNIQUE(character_id, blocked_name)
            );
            CREATE INDEX IF NOT EXISTS idx_blocked_char ON character_blocked_users(character_id);
            """;
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<FriendRecord> GetFriends(int characterId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT character_id, id, friend_name FROM character_friends WHERE character_id = $charId ORDER BY id ASC;";
        cmd.Parameters.AddWithValue("$charId", characterId);

        var list = new List<FriendRecord>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new FriendRecord(r.GetInt32(0), r.GetInt32(1), r.GetString(2)));
        return list;
    }

    public int AddFriend(int characterId, string friendName)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO character_friends (character_id, friend_name)
            VALUES ($charId, $name);
            SELECT id FROM character_friends WHERE character_id = $charId AND friend_name = $name;
            """;
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$name", friendName.Trim());
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public bool RemoveFriend(int characterId, int friendId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM character_friends WHERE character_id = $charId AND id = $id;";
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$id", friendId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public IReadOnlyList<BlockedUserRecord> GetBlockedUsers(int characterId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT character_id, id, blocked_name FROM character_blocked_users WHERE character_id = $charId ORDER BY id ASC;";
        cmd.Parameters.AddWithValue("$charId", characterId);

        var list = new List<BlockedUserRecord>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new BlockedUserRecord(r.GetInt32(0), r.GetInt32(1), r.GetString(2)));
        return list;
    }

    public int BlockUser(int characterId, string blockedName)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO character_blocked_users (character_id, blocked_name)
            VALUES ($charId, $name);
            SELECT id FROM character_blocked_users WHERE character_id = $charId AND blocked_name = $name;
            """;
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$name", blockedName.Trim());
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public bool UnblockUser(int characterId, int blockId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM character_blocked_users WHERE character_id = $charId AND id = $id;";
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$id", blockId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool IsBlocked(int characterId, string playerName)
    {
        if (string.IsNullOrWhiteSpace(playerName))
            return false;

        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM character_blocked_users WHERE character_id = $charId AND blocked_name = $name LIMIT 1;";
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$name", playerName.Trim());
        return cmd.ExecuteScalar() is not null;
    }
}
