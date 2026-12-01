// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Database;

/// <summary>
/// Persistence store for per-character learned skills, active glyphs/crests,
/// and client UI/hotbar settings.
/// </summary>
public interface ICharacterSettingsStore
{
    bool LearnSkill(int characterId, uint skillId);
    IReadOnlyList<uint> GetLearnedSkills(int characterId);
    void SaveUserSettings(int characterId, byte[] data);
    byte[]? GetUserSettings(int characterId);
    void SaveAccountSettings(string accountName, byte[] data);
    byte[]? GetAccountSettings(string accountName);
    IReadOnlyList<int> GetActiveCrests(int characterId);
    void SetCrestActive(int characterId, int crestId, bool enabled);
    void ReplaceActiveCrests(int characterId, IEnumerable<int> crestIds);
    bool RecordVisitedSection(int characterId, uint mapId, uint guardId, uint sectionId);
    IReadOnlyList<(uint MapId, uint GuardId, uint SectionId)> GetVisitedSections(int characterId);
}
