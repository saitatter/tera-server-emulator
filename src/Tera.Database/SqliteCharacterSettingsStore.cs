// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Database;

/// <summary>
/// SQLite-backed store for character learned skills, active glyphs/crests,
/// and client user/account settings blobs.
/// </summary>
public sealed class SqliteCharacterSettingsStore : ICharacterSettingsStore
{
    private readonly SqliteDatabase _db;

    public SqliteCharacterSettingsStore(string databasePath)
        : this(new SqliteDatabase(databasePath))
    {
    }

    public SqliteCharacterSettingsStore(SqliteDatabase db)
    {
        _db = db;
        EnsureSchema();
    }

    private void EnsureSchema()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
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
            CREATE TABLE IF NOT EXISTS character_visited_sections (
                character_id INTEGER NOT NULL,
                map_id INTEGER NOT NULL,
                guard_id INTEGER NOT NULL,
                section_id INTEGER NOT NULL,
                PRIMARY KEY (character_id, map_id, guard_id, section_id)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public bool LearnSkill(int characterId, uint skillId)
    {
        if (skillId == 0)
            return false;
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO character_learned_skills (character_id, skill_id)
            VALUES ($charId, $skillId);
            """;
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$skillId", (long)skillId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public IReadOnlyList<uint> GetLearnedSkills(int characterId)
    {
        using var conn = _db.OpenConnection();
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
        using var conn = _db.OpenConnection();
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
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT settings_blob FROM character_client_settings WHERE character_id = $charId;";
        cmd.Parameters.AddWithValue("$charId", characterId);
        return cmd.ExecuteScalar() as byte[];
    }

    public void SaveAccountSettings(string accountName, byte[] data)
    {
        if (string.IsNullOrWhiteSpace(accountName))
            return;
        using var conn = _db.OpenConnection();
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
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT settings_blob FROM account_client_settings WHERE account_name = $acc;";
        cmd.Parameters.AddWithValue("$acc", accountName);
        return cmd.ExecuteScalar() as byte[];
    }

    public IReadOnlyList<int> GetActiveCrests(int characterId)
    {
        using var conn = _db.OpenConnection();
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
        using var conn = _db.OpenConnection();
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
        using var conn = _db.OpenConnection();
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

    public bool RecordVisitedSection(int characterId, uint mapId, uint guardId, uint sectionId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO character_visited_sections (character_id, map_id, guard_id, section_id)
            VALUES ($charId, $mapId, $guardId, $sectionId);
            """;
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$mapId", (long)mapId);
        cmd.Parameters.AddWithValue("$guardId", (long)guardId);
        cmd.Parameters.AddWithValue("$sectionId", (long)sectionId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public IReadOnlyList<(uint MapId, uint GuardId, uint SectionId)> GetVisitedSections(int characterId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT map_id, guard_id, section_id
            FROM character_visited_sections
            WHERE character_id = $charId
            ORDER BY map_id ASC, guard_id ASC, section_id ASC;
            """;
        cmd.Parameters.AddWithValue("$charId", characterId);
        var list = new List<(uint, uint, uint)>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(((uint)r.GetInt64(0), (uint)r.GetInt64(1), (uint)r.GetInt64(2)));
        return list;
    }
}
