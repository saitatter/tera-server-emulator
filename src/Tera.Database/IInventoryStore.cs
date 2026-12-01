// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Database;

public interface IInventoryStore
{
    IReadOnlyList<InventoryItemRecord> GetByCharacter(int characterId, uint? container = null);
    InventoryItemRecord? GetBySlot(int characterId, uint container, uint slot);
    InventoryItemRecord? GetByDbId(int characterId, long dbId);
    long AddItem(int characterId, uint itemId, uint amount, uint container = 0, uint? preferredSlot = null, uint enchant = 0, bool soulbound = false);
    bool MoveOrSwap(int characterId, uint fromContainer, uint fromSlot, uint toContainer, uint toSlot, bool allowSwap = true);
    bool ApplyInventoryOrder(int characterId, IReadOnlyDictionary<long, uint> slots);
    bool ConsumeOrDelete(int characterId, uint container, uint slot, uint amount);
    void EnsureStarterItems(int characterId);
    void EnsureStarterEquipment(int characterId, int characterClass);
    bool LearnSkill(int characterId, uint skillId);
    IReadOnlyList<uint> GetLearnedSkills(int characterId);
    void SaveUserSettings(int characterId, byte[] data);
    byte[]? GetUserSettings(int characterId);
    void SaveAccountSettings(string accountName, byte[] data);
    byte[]? GetAccountSettings(string accountName);
    IReadOnlyList<int> GetActiveCrests(int characterId);
    void SetCrestActive(int characterId, int crestId, bool enabled);
    void ReplaceActiveCrests(int characterId, IEnumerable<int> crestIds);
}
