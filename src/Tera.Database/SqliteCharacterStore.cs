// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Data.Sqlite;

namespace Tera.Database;

/// <summary>
/// SQLite-backed character store (auto-creates schema on first run).
/// </summary>
public sealed class SqliteCharacterStore : ICharacterStore
{
    private readonly string _connectionString;

    public SqliteCharacterStore(string databasePath)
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
            CREATE TABLE IF NOT EXISTS characters (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                account_name TEXT NOT NULL,
                name TEXT NOT NULL COLLATE NOCASE UNIQUE,
                gender INTEGER NOT NULL,
                race INTEGER NOT NULL,
                class INTEGER NOT NULL,
                appearance BLOB NOT NULL,
                details BLOB NOT NULL,
                shape BLOB NOT NULL,
                appearance2 INTEGER NOT NULL DEFAULT 100,
                level INTEGER NOT NULL DEFAULT 1,
                exp INTEGER NOT NULL DEFAULT 0,
                hp INTEGER NOT NULL DEFAULT 5000,
                mp INTEGER NOT NULL DEFAULT 2000,
                money INTEGER NOT NULL DEFAULT 100000,
                world_id INTEGER NOT NULL DEFAULT 1,
                guard_id INTEGER NOT NULL DEFAULT 2,
                section_id INTEGER NOT NULL DEFAULT 8,
                zone_id INTEGER NOT NULL DEFAULT 5,
                x REAL NOT NULL DEFAULT 16260.0,
                y REAL NOT NULL DEFAULT 1253.0,
                z REAL NOT NULL DEFAULT -4410.0,
                heading INTEGER NOT NULL DEFAULT 0,
                lobby_slot INTEGER NOT NULL DEFAULT 1,
                last_logout_time INTEGER NOT NULL DEFAULT 0,
                created_at_unix INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_characters_account ON characters(account_name);
            """;
        cmd.ExecuteNonQuery();

        // Add position columns if an existing local dev DB was created before Phase 3
        foreach (string alter in new[]
        {
            "ALTER TABLE characters ADD COLUMN zone_id INTEGER NOT NULL DEFAULT 5;",
            "ALTER TABLE characters ADD COLUMN x REAL NOT NULL DEFAULT 16260.0;",
            "ALTER TABLE characters ADD COLUMN y REAL NOT NULL DEFAULT 1253.0;",
            "ALTER TABLE characters ADD COLUMN z REAL NOT NULL DEFAULT -4410.0;",
            "ALTER TABLE characters ADD COLUMN heading INTEGER NOT NULL DEFAULT 0;",
            "ALTER TABLE characters ADD COLUMN exp INTEGER NOT NULL DEFAULT 0;",
            "ALTER TABLE characters ADD COLUMN money INTEGER NOT NULL DEFAULT 100000;"
        })
        {
            try
            {
                using var alterCmd = conn.CreateCommand();
                alterCmd.CommandText = alter;
                alterCmd.ExecuteNonQuery();
            }
            catch (SqliteException)
            {
                // Column already exists
            }
        }
    }

    public IReadOnlyList<CharacterRecord> GetByAccount(string accountName)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, account_name, name, gender, race, class, appearance, details, shape,
                   appearance2, level, exp, hp, mp, money, world_id, guard_id, section_id,
                   zone_id, x, y, z, heading, lobby_slot, last_logout_time, created_at_unix
            FROM characters
            WHERE account_name = $account
            ORDER BY lobby_slot ASC, id ASC;
            """;
        cmd.Parameters.AddWithValue("$account", accountName);

        var list = new List<CharacterRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadRecord(reader));
        }
        return list;
    }

    public CharacterRecord? GetById(int id)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, account_name, name, gender, race, class, appearance, details, shape,
                   appearance2, level, exp, hp, mp, money, world_id, guard_id, section_id,
                   zone_id, x, y, z, heading, lobby_slot, last_logout_time, created_at_unix
            FROM characters
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);

        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadRecord(reader) : null;
    }

    public bool IsNameTaken(string name)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM characters WHERE name = $name LIMIT 1;";
        cmd.Parameters.AddWithValue("$name", name);
        return cmd.ExecuteScalar() is not null;
    }

    public int Create(CharacterRecord character)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var slotCmd = conn.CreateCommand();
        slotCmd.CommandText = "SELECT COALESCE(MAX(lobby_slot), 0) + 1 FROM characters WHERE account_name = $account;";
        slotCmd.Parameters.AddWithValue("$account", character.AccountName);
        int nextSlot = Convert.ToInt32(slotCmd.ExecuteScalar());

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO characters (
                account_name, name, gender, race, class, appearance, details, shape,
                appearance2, level, exp, hp, mp, money, world_id, guard_id, section_id,
                zone_id, x, y, z, heading, lobby_slot, last_logout_time, created_at_unix
            ) VALUES (
                $account, $name, $gender, $race, $class, $appearance, $details, $shape,
                $appearance2, $level, $exp, $hp, $mp, $money, $worldId, $guardId, $sectionId,
                $zoneId, $x, $y, $z, $heading, $lobbySlot, $lastLogout, $createdAt
            );
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$account", character.AccountName);
        cmd.Parameters.AddWithValue("$name", character.Name);
        cmd.Parameters.AddWithValue("$gender", character.Gender);
        cmd.Parameters.AddWithValue("$race", character.Race);
        cmd.Parameters.AddWithValue("$class", character.Class);
        cmd.Parameters.AddWithValue("$appearance", character.Appearance);
        cmd.Parameters.AddWithValue("$details", character.Details);
        cmd.Parameters.AddWithValue("$shape", character.Shape);
        cmd.Parameters.AddWithValue("$appearance2", character.Appearance2);
        cmd.Parameters.AddWithValue("$level", character.Level);
        cmd.Parameters.AddWithValue("$exp", character.Exp);
        cmd.Parameters.AddWithValue("$hp", character.Hp);
        cmd.Parameters.AddWithValue("$mp", character.Mp);
        cmd.Parameters.AddWithValue("$money", character.Money);
        cmd.Parameters.AddWithValue("$worldId", character.WorldId);
        cmd.Parameters.AddWithValue("$guardId", character.GuardId);
        cmd.Parameters.AddWithValue("$sectionId", character.SectionId);
        cmd.Parameters.AddWithValue("$zoneId", character.ZoneId);
        cmd.Parameters.AddWithValue("$x", character.X);
        cmd.Parameters.AddWithValue("$y", character.Y);
        cmd.Parameters.AddWithValue("$z", character.Z);
        cmd.Parameters.AddWithValue("$heading", character.Heading);
        cmd.Parameters.AddWithValue("$lobbySlot", nextSlot);
        cmd.Parameters.AddWithValue("$lastLogout", now);
        cmd.Parameters.AddWithValue("$createdAt", now);

        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public bool Delete(int id, string accountName)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM characters WHERE id = $id AND account_name = $account;";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$account", accountName);
        return cmd.ExecuteNonQuery() > 0;
    }

    public void UpdateLobbySlots(string accountName, IReadOnlyList<(int CharacterId, int Slot)> slots)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var tx = conn.BeginTransaction();

        foreach (var (charId, slot) in slots)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE characters SET lobby_slot = $slot WHERE id = $id AND account_name = $account;";
            cmd.Parameters.AddWithValue("$slot", slot);
            cmd.Parameters.AddWithValue("$id", charId);
            cmd.Parameters.AddWithValue("$account", accountName);
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public void UpdateLocation(int id, int zoneId, float x, float y, float z, short heading)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE characters
            SET zone_id = $zoneId, x = $x, y = $y, z = $z, heading = $heading, last_logout_time = $now
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$zoneId", zoneId);
        cmd.Parameters.AddWithValue("$x", x);
        cmd.Parameters.AddWithValue("$y", y);
        cmd.Parameters.AddWithValue("$z", z);
        cmd.Parameters.AddWithValue("$heading", heading);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public void UpdateProgression(int id, int level, long exp, long hp, int mp, long money)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE characters
            SET level = $level, exp = $exp, hp = $hp, mp = $mp, money = $money
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$level", level);
        cmd.Parameters.AddWithValue("$exp", exp);
        cmd.Parameters.AddWithValue("$hp", hp);
        cmd.Parameters.AddWithValue("$mp", mp);
        cmd.Parameters.AddWithValue("$money", money);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    private static CharacterRecord ReadRecord(SqliteDataReader r) => new()
    {
        Id = r.GetInt32(0),
        AccountName = r.GetString(1),
        Name = r.GetString(2),
        Gender = r.GetInt32(3),
        Race = r.GetInt32(4),
        Class = r.GetInt32(5),
        Appearance = (byte[])r.GetValue(6),
        Details = (byte[])r.GetValue(7),
        Shape = (byte[])r.GetValue(8),
        Appearance2 = r.GetInt32(9),
        Level = r.GetInt32(10),
        Exp = r.GetInt64(11),
        Hp = r.GetInt64(12),
        Mp = r.GetInt32(13),
        Money = r.GetInt64(14),
        WorldId = r.GetInt32(15),
        GuardId = r.GetInt32(16),
        SectionId = r.GetInt32(17),
        ZoneId = r.GetInt32(18),
        X = r.GetFloat(19),
        Y = r.GetFloat(20),
        Z = r.GetFloat(21),
        Heading = r.GetInt16(22),
        LobbySlot = r.GetInt32(23),
        LastLogoutTime = r.GetInt64(24),
        CreatedAtUnix = r.GetInt64(25)
    };
}
