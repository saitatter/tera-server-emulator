// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Database;

/// <summary>
/// Persisted character quest state stored in SQLite.
/// </summary>
public sealed record CharacterQuestRecord
{
    public int CharacterId { get; init; }
    public int QuestId { get; init; }
    public int Step { get; init; } = 1;
    public int Progress { get; init; }
    public int TargetCount { get; init; } = 3;
    public bool Completed { get; init; }
    public bool ReadyToTurnIn => Step == 0 && !Completed;
}

public readonly record struct QuestObjectiveCredit(int Index, int RequiredCount);

public readonly record struct QuestInventoryChange(uint ItemId, int Amount, bool RestoreMissing = false);
