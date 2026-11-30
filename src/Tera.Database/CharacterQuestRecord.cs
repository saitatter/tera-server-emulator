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
}
