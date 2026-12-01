// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Data.Sqlite;

namespace Tera.Database;

/// <summary>
/// SQLite-backed character quest persistence store.
/// </summary>
public sealed class SqliteQuestStore : IQuestStore
{
    private readonly SqliteDatabase _db;

    public SqliteQuestStore(string databasePath)
        : this(new SqliteDatabase(databasePath))
    {
    }

    public SqliteQuestStore(SqliteDatabase db)
    {
        _db = db;
        EnsureSchema();
    }

    private void EnsureSchema()
    {
        using var conn = _db.OpenConnection();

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
            CREATE TABLE IF NOT EXISTS quest_objective_progress (
                character_id INTEGER NOT NULL,
                quest_id INTEGER NOT NULL,
                task_id INTEGER NOT NULL,
                objective_index INTEGER NOT NULL,
                progress INTEGER NOT NULL,
                PRIMARY KEY (character_id, quest_id, task_id, objective_index)
            );
            CREATE TABLE IF NOT EXISTS quest_completion_times (
                character_id INTEGER NOT NULL,
                quest_id INTEGER NOT NULL,
                completion_time INTEGER NOT NULL,
                PRIMARY KEY (character_id, quest_id)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<CharacterQuestRecord> GetByCharacter(int characterId, bool includeCompleted = false)
    {
        using var conn = _db.OpenConnection();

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
        using var conn = _db.OpenConnection();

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

    public IReadOnlyDictionary<int, long> GetCompletionTimes(int characterId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT quest_id, completion_time FROM quest_completion_times WHERE character_id = $charId;";
        cmd.Parameters.AddWithValue("$charId", characterId);
        using var reader = cmd.ExecuteReader();
        var results = new Dictionary<int, long>();
        while (reader.Read())
            results.Add(reader.GetInt32(0), reader.GetInt64(1));
        return results;
    }

    public IReadOnlyDictionary<int, int> GetObjectiveProgress(int characterId, int questId, int taskId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT objective_index, progress FROM quest_objective_progress
            WHERE character_id = $charId AND quest_id = $questId AND task_id = $taskId;
            """;
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$questId", questId);
        cmd.Parameters.AddWithValue("$taskId", taskId);

        var result = new Dictionary<int, int>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            result.Add(reader.GetInt32(0), reader.GetInt32(1));
        return result;
    }

    public bool Accept(int characterId, int questId, int step, int targetCount)
    {
        using var conn = _db.OpenConnection();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO character_quests (character_id, quest_id, step, progress, target_count, completed)
            VALUES ($charId, $questId, $step, 0, $targetCount, 0);
            """;
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$questId", questId);
        cmd.Parameters.AddWithValue("$step", step);
        cmd.Parameters.AddWithValue("$targetCount", targetCount);
        return cmd.ExecuteNonQuery() > 0;
    }

    public CharacterQuestRecord? RecordObjectives(int characterId, int questId, int step, int targetCount,
        IReadOnlyList<QuestObjectiveCredit> credits, int nextStep, int nextTargetCount,
        IReadOnlyList<QuestInventoryChange>? completionItems = null, CharacterProgression? stepReward = null,
        QuestTravel? travel = null)
    {
        if (credits.Count == 0 || step <= 0 || targetCount <= 0)
            return null;

        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();

        using var credit = CreateQuestCommand(conn, tx, characterId, questId);
        credit.CommandText = """
            INSERT INTO quest_objective_progress (character_id, quest_id, task_id, objective_index, progress)
            SELECT $charId, $questId, $step, $objective, 1
            WHERE EXISTS (SELECT 1 FROM character_quests
                WHERE character_id = $charId AND quest_id = $questId AND step = $step AND completed = 0)
            ON CONFLICT (character_id, quest_id, task_id, objective_index)
            DO UPDATE SET progress = progress + 1 WHERE progress < $required;
            """;
        credit.Parameters.AddWithValue("$step", step);
        var index = credit.Parameters.Add("$objective", SqliteType.Integer);
        var required = credit.Parameters.Add("$required", SqliteType.Integer);
        int changed = 0;
        foreach (var objective in credits)
        {
            index.Value = objective.Index;
            required.Value = objective.RequiredCount;
            changed += credit.ExecuteNonQuery();
        }

        if (changed == 0)
            return null;

        using var progress = CreateQuestCommand(conn, tx, characterId, questId);
        progress.CommandText = """
            SELECT SUM(progress) FROM quest_objective_progress
            WHERE character_id = $charId AND quest_id = $questId AND task_id = $step;
            """;
        progress.Parameters.AddWithValue("$step", step);
        int total = Convert.ToInt32(progress.ExecuteScalar());
        bool advanced = total >= targetCount;
        if (advanced && completionItems is not null
            && !SqliteInventoryStore.ApplyQuestItems(conn, tx, characterId, completionItems))
            return null;
        if (advanced && stepReward is { } progression
            && !SqliteCharacterStore.WriteProgression(conn, tx, characterId, progression))
            return null;
        if (advanced)
            WriteTravel(conn, tx, characterId, travel);

        using var update = CreateQuestCommand(conn, tx, characterId, questId);
        update.CommandText = """
            UPDATE character_quests
            SET step = $step, progress = $progress, target_count = $goal
            WHERE character_id = $charId AND quest_id = $questId
            RETURNING character_id, quest_id, step, progress, target_count, completed;
            """;
        update.Parameters.AddWithValue("$step", advanced ? nextStep : step);
        update.Parameters.AddWithValue("$progress", advanced && nextStep != 0 ? 0 : total);
        update.Parameters.AddWithValue("$goal", advanced && nextStep != 0 ? nextTargetCount : targetCount);
        CharacterQuestRecord result;
        using (var reader = update.ExecuteReader())
        {
            reader.Read();
            result = ReadRecord(reader);
        }
        tx.Commit();
        return result;
    }

    public CharacterQuestRecord? AdvanceStep(int characterId, int questId, int expectedStep, int nextStep, int nextTargetCount,
        QuestTravel? travel = null, IReadOnlyList<QuestInventoryChange>? completionItems = null,
        CharacterProgression? stepReward = null)
    {
        if (expectedStep <= 0)
            return null;

        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();

        using var update = CreateQuestCommand(conn, tx, characterId, questId);
        update.CommandText = """
            UPDATE character_quests
            SET step = $nextStep, progress = 0, target_count = $goal
            WHERE character_id = $charId AND quest_id = $questId AND step = $expectedStep AND completed = 0
            RETURNING character_id, quest_id, step, progress, target_count, completed;
            """;
        update.Parameters.AddWithValue("$expectedStep", expectedStep);
        update.Parameters.AddWithValue("$nextStep", nextStep);
        update.Parameters.AddWithValue("$goal", nextStep != 0 ? nextTargetCount : 0);

        using var reader = update.ExecuteReader();
        if (!reader.Read())
            return null;

        var result = ReadRecord(reader);
        reader.Close();
        if (completionItems is { Count: > 0 }
            && !SqliteInventoryStore.ApplyQuestItems(conn, tx, characterId, completionItems))
            return null;
        if (stepReward is { } progression
            && !SqliteCharacterStore.WriteProgression(conn, tx, characterId, progression))
            return null;
        WriteTravel(conn, tx, characterId, travel);
        tx.Commit();
        return result;
    }

    public bool Complete(int characterId, int questId, CharacterProgression? reward = null,
        IReadOnlyList<QuestInventoryChange>? rewardItems = null, IReadOnlyList<QuestStart>? followUps = null)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE character_quests
            SET completed = 1
            WHERE character_id = $charId AND quest_id = $questId AND completed = 0 AND step = 0;
            """;
        cmd.Parameters.AddWithValue("$charId", characterId);
        cmd.Parameters.AddWithValue("$questId", questId);
        if (cmd.ExecuteNonQuery() == 0)
            return false;
        if (reward is { } progression && !SqliteCharacterStore.WriteProgression(conn, tx, characterId, progression))
            return false;
        if (rewardItems is { Count: > 0 } && !SqliteInventoryStore.ApplyQuestItems(conn, tx, characterId, rewardItems))
            return false;

        cmd.CommandText = """
            INSERT INTO quest_completion_times (character_id, quest_id, completion_time)
            VALUES ($charId, $questId, unixepoch());
            """;
        cmd.ExecuteNonQuery();
        if (followUps is not null)
        {
            foreach (var next in followUps)
            {
                using var start = CreateQuestCommand(conn, tx, characterId, next.QuestId);
                start.CommandText = """
                    INSERT OR IGNORE INTO character_quests (character_id, quest_id, step, progress, target_count, completed)
                    VALUES ($charId, $questId, $step, 0, $goal, 0);
                    """;
                start.Parameters.AddWithValue("$step", next.Step);
                start.Parameters.AddWithValue("$goal", next.TargetCount);
                start.ExecuteNonQuery();
            }
        }
        tx.Commit();
        return true;
    }

    private static void WriteTravel(SqliteConnection conn, SqliteTransaction tx, int characterId, QuestTravel? travel)
    {
        if (travel is { } destination)
            SqliteCharacterStore.WriteLocation(conn, tx, characterId, destination.ZoneId, destination.X, destination.Y,
                destination.Z, destination.Heading, logoutTime: null);
    }

    public bool Abandon(int characterId, int questId)
    {
        using var conn = _db.OpenConnection();

        using var tx = conn.BeginTransaction();
        using var cmd = CreateQuestCommand(conn, tx, characterId, questId);
        cmd.CommandText = "DELETE FROM character_quests WHERE character_id = $charId AND quest_id = $questId AND completed = 0;";
        if (cmd.ExecuteNonQuery() == 0)
            return false;
        cmd.CommandText = "DELETE FROM quest_objective_progress WHERE character_id = $charId AND quest_id = $questId;";
        cmd.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    private static SqliteCommand CreateQuestCommand(SqliteConnection conn, SqliteTransaction tx, int characterId, int questId)
    {
        var command = conn.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$charId", characterId);
        command.Parameters.AddWithValue("$questId", questId);
        return command;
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
