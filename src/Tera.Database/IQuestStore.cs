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
        IReadOnlyList<QuestInventoryChange>? completionItems = null, CharacterProgression? stepReward = null,
        QuestTravel? travel = null);
    CharacterQuestRecord? AdvanceStep(int characterId, int questId, int expectedStep, int nextStep, int nextTargetCount,
        QuestTravel? travel = null, IReadOnlyList<QuestInventoryChange>? completionItems = null,
        CharacterProgression? stepReward = null);
    bool Complete(int characterId, int questId, CharacterProgression? reward = null,
        IReadOnlyList<QuestInventoryChange>? rewardItems = null, IReadOnlyList<QuestStart>? followUps = null);
    bool Abandon(int characterId, int questId);
}

public readonly record struct QuestTravel(int ZoneId, float X, float Y, float Z, short Heading);
public readonly record struct QuestStart(int QuestId, int Step, int TargetCount);
