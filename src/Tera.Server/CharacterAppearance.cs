// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Database;
using Tera.Protocol.Generated;

namespace Tera.Server;

/// <summary>
/// Unified snapshot of a character's equipped gear, style items, and weapon enchant
/// used across S_LOGIN, S_GET_USER_LIST, S_SPAWN_USER, and S_USER_EXTERNAL_CHANGE.
/// </summary>
internal readonly record struct CharacterAppearance(
    IReadOnlyDictionary<uint, uint> Equipped,
    uint WeaponEnchant)
{
    public static readonly CharacterAppearance Empty = new(new Dictionary<uint, uint>(), 0);

    public uint Weapon => Equipped.GetValueOrDefault(1u);
    public uint Body => Equipped.GetValueOrDefault(3u);
    public uint Hand => Equipped.GetValueOrDefault(4u);
    public uint Feet => Equipped.GetValueOrDefault(5u);
    public uint Underwear => Equipped.GetValueOrDefault(11u);
    public uint Head => Equipped.GetValueOrDefault(12u);
    public uint Face => Equipped.GetValueOrDefault(13u);
    public uint StyleHead => Equipped.GetValueOrDefault(14u);
    public uint StyleFace => Equipped.GetValueOrDefault(15u);
    public uint StyleWeapon => Equipped.GetValueOrDefault(16u);
    public uint StyleBody => Equipped.GetValueOrDefault(17u);
    public uint StyleBack => Equipped.GetValueOrDefault(18u);
    public uint StyleFootprint => Equipped.GetValueOrDefault(21u);

    public static CharacterAppearance FromItems(IReadOnlyList<InventoryItemRecord> items)
    {
        if (items.Count == 0)
            return Empty;

        var map = new Dictionary<uint, uint>(items.Count);
        uint weaponEnchant = 0;
        foreach (var item in items)
        {
            if (map.TryAdd(item.Slot, item.ItemId) && item.Slot == 1)
                weaponEnchant = item.Enchant;
        }
        return new CharacterAppearance(map, weaponEnchant);
    }

    public static CharacterAppearance Load(IInventoryStore store, int characterId) =>
        FromItems(store.GetByCharacter(characterId, SqliteInventoryStore.ContainerEquipment));

    public SUserExternalChangePacket ToExternalChangePacket(ulong gameId) => new()
    {
        GameId = gameId,
        Weapon = Weapon,
        Body = Body,
        Hand = Hand,
        Feet = Feet,
        Underwear = Underwear,
        Head = Head,
        Face = Face,
        WeaponEnchant = WeaponEnchant,
        StyleHead = StyleHead,
        StyleFace = StyleFace,
        StyleBack = StyleBack,
        StyleWeapon = StyleWeapon,
        StyleBody = StyleBody,
        StyleFootprint = StyleFootprint
    };
}
