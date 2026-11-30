// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Data.Sqlite;

namespace Tera.Database;

/// <summary>
/// SQLite-backed character quest persistence store.
/// </summary>
public sealed class SqliteQuestStore : IQuestStore
{
    private readonly string _connectionString;

    public SqliteQuestStore(string databasePath)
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
            CREATE TABLE IF NOT EXISTS character_quests (
                character_id INTEGER NOT NULL,
                quest_id INTEGER NOT NULL,
                step INTEGER NOT NULL DEFAULT 1,
                progress INTEGER NOT NULL DEFAULT 0,
                target_count INTEGER NOT NULL DEFAULT 3,
                completed INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (character_id, quest_id)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<CharacterQuestRecord> GetByCharacter(int characterId, bool includeCompleted = false)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = includeCompleted
            ? "SELECT character_id, quest_id, step, progress, target_count, completed FROM character_quests WHERE character_id = $charId ORDER BY quest_id ASC;"
            : "SELECT character_id, quest_id, step, progress, target_count, completed FROM character_quests WHERE character_id = $charId AND completed = 0 ORDER BY quest_id ASC;";
        cmd.Parameters.AddWithValue("$charId", characterId);

        var list = new List<CharacterQuestRecord>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(ReadRecord(r));
        return list;
    }

    public CharacterQuestRecord? Get(int characterId, int questId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT character_id, quest_id, step, progress, target_count, completed
            FROM character_quests
            WHERE character_id = $charId AND quest_id = $questId;
            """;
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$questId", questId);

        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadRecord(r) : null;
    }

    public void Accept(int characterId, int questId, int targetCount = 3)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO character_quests (character_id, quest_id, step, progress, target_count, completed)
            VALUES ($charId, $questId, 1, 0, $targetCount, 0);
            """;
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$questId", questId);
        cmd.Parameters.AddWithValue("$targetCount", Math.Max(1, targetCount));
        cmd.ExecuteNonQuery();
    }

    public CharacterQuestRecord? IncrementProgress(int characterId, int questId, int delta = 1)
    {
        var existing = Get(characterId, questId);
        if (existing is null || existing.Completed)
            return existing;

        int nextProgress = Math.Min(existing.TargetCount, existing.Progress + Math.Max(1, delta));
        int nextStep = nextProgress >= existing.TargetCount ? 2 : existing.Step;

        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE character_quests
            SET progress = $progress, step = $step
            WHERE character_id = $charId AND quest_id = $questId;
            """;
        cmd.Parameters.AddWithValue("$progress", nextProgress);
        cmd.Parameters.AddWithValue("$step", nextStep);
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$questId", questId);
        cmd.ExecuteNonQuery();

        return existing with { Progress = nextProgress, Step = nextStep };
    }

    public bool Complete(int characterId, int questId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE character_quests
            SET completed = 1, progress = target_count, step = 2
            WHERE character_id = $charId AND quest_id = $questId AND completed = 0;
            """;
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$questId", questId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool Abandon(int characterId, int questId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM character_quests WHERE character_id = $charId AND quest_id = $questId AND completed = 0;";
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$questId", questId);
        return cmd.ExecuteNonQuery() > 0;
    }

    private static CharacterQuestRecord ReadRecord(SqliteDataReader r) => new()
    {
        CharacterId = r.GetInt32(0),
        QuestId = r.GetInt32(1),
        Step = r.GetInt32(2),
        Progress = r.GetInt32(3),
        TargetCount = r.GetInt32(4),
        Completed = r.GetInt32(5) != 0
    };
}
