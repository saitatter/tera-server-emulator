// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Database;

public interface ICharacterStore
{
    IReadOnlyList<CharacterRecord> GetByAccount(string accountName);
    CharacterRecord? GetById(int id);
    bool IsNameTaken(string name);
    int Create(CharacterRecord character);
    int? TryCreate(CharacterRecord character, int maxCharacters);
    bool Delete(int id, string accountName);
    void UpdateLobbySlots(string accountName, IReadOnlyList<(int CharacterId, int Slot)> slots);
    void UpdateLocation(int id, int zoneId, float x, float y, float z, short heading);
    void UpdateProgression(int id, int level, long exp, long hp, int mp, long money);
    void SaveWorldState(int id, int zoneId, float x, float y, float z, short heading, CharacterProgression progression);
}
