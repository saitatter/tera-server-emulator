// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Database;

public interface IQuestStore
{
    IReadOnlyList<CharacterQuestRecord> GetByCharacter(int characterId, bool includeCompleted = false);
    CharacterQuestRecord? Get(int characterId, int questId);
    IReadOnlyDictionary<int, int> GetObjectiveProgress(int characterId, int questId, int taskId);
    IReadOnlyDictionary<int, long> GetCompletionTimes(int characterId);
    bool Accept(int characterId, int questId, int step, int targetCount);
    CharacterQuestRecord? RecordObjectives(int characterId, int questId, int step, int targetCount,
        IReadOnlyList<QuestObjectiveCredit> credits, int nextStep, int nextTargetCount,
        IReadOnlyList<QuestInventoryChange>? completionItems = null);
    CharacterQuestRecord? AdvanceStep(int characterId, int questId, int expectedStep, int nextStep, int nextTargetCount);
    bool Complete(int characterId, int questId, CharacterProgression? reward = null);
    bool Abandon(int characterId, int questId);
}
