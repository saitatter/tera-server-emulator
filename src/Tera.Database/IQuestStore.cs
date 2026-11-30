// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Database;

public interface IQuestStore
{
    IReadOnlyList<CharacterQuestRecord> GetByCharacter(int characterId, bool includeCompleted = false);
    CharacterQuestRecord? Get(int characterId, int questId);
    void Accept(int characterId, int questId, int targetCount = 3);
    CharacterQuestRecord? IncrementProgress(int characterId, int questId, int delta = 1);
    bool Complete(int characterId, int questId, CharacterProgression? reward = null);
    bool Abandon(int characterId, int questId);
}
