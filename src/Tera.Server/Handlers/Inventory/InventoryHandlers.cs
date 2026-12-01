// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed partial class InventoryHandlers
{
    public const uint GoldItemId = 20000000;
    public const uint HealthPotionId = 6550;
    public const uint ManaPotionId = 6552;
    public const uint CampfireItemId = 600;

    private readonly IInventoryStore _inventory;
    private readonly IPlayerServicesStore? _services;
    private readonly WorldManager _world;
    private readonly WorldHandlers _worldHandlers;
    private readonly GameDataCatalog _catalog;
    private readonly WorldHooks _hooks;

    internal InventoryHandlers(IInventoryStore inventory, WorldManager world, WorldHandlers worldHandlers,
        GameDataCatalog? catalog = null, IPlayerServicesStore? services = null, WorldHooks? hooks = null)
    {
        _inventory = inventory;
        _services = services ?? inventory as IPlayerServicesStore;
        _world = world;
        _worldHandlers = worldHandlers;
        _catalog = catalog ?? GameDataCatalog.Empty;
        _hooks = hooks ?? new WorldHooks();
    }

    public async Task SendInventoryAsync(ClientSession session, CancellationToken ct, bool open = false,
        bool requested = false, uint? requestedContainer = null)
    {
        if (session.ActiveCharacter is null)
            return;

        int charId = session.ActiveCharacter.Id;
        bool fullRefresh = requestedContainer is null || open || requestedContainer == SqliteInventoryStore.ContainerEquipment;
        if (fullRefresh)
        {
            _inventory.EnsureStarterItems(charId);
            SyncEquippedStats(session);
            await session.SendPacketAsync(new SInvenUserdataPacket { GameId = session.GameId }.Encode(), ct);
        }

        uint[] containers = requestedContainer is { } selected
            ? [selected] : [SqliteInventoryStore.ContainerInventory, SqliteInventoryStore.ContainerEquipment];
        for (int index = 0; index < containers.Length; index++)
        {
            uint container = containers[index];
            var entries = _inventory.GetByCharacter(charId, container).Select(item => new InventoryItemEntry
            {
                Id = (int)item.ItemId,
                DbId = (ulong)item.DbId,
                OwnerId = (ulong)charId,
                Slot = item.Slot,
                Amount = (int)item.Amount,
                Enchant = (int)item.Enchant,
                SoulboundStatus = item.Soulbound ? 1 : 0
            }).ToArray();

            await session.SendPacketAsync(new SItemlistPacket
            {
                Items = entries,
                GameId = session.GameId,
                Container = (int)container,
                Size = (int)(container == SqliteInventoryStore.ContainerInventory
                    ? SqliteInventoryStore.MaxInventorySlots : SqliteInventoryStore.MaxEquipmentSlots),
                Money = session.Money,
                Open = open,
                Requested = requested,
                LastInBatch = index == containers.Length - 1
            }.Encode(), ct);
        }
    }

    public async Task<bool> GiveItemAsync(ClientSession session, uint itemId, uint amount, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || _inventory.AddItem(character.Id, itemId, amount) == 0)
            return false;

        await SendInventoryAsync(session, ct);
        return true;
    }

    internal CharacterAppearance GetAppearance(int characterId) =>
        CharacterAppearance.Load(_inventory, characterId);

    private Task BroadcastExternalChangeAsync(ClientSession session, CancellationToken ct) =>
        session.ActiveCharacter is { } character
            ? _world.BroadcastInZoneAsync(session.Space, GetAppearance(character.Id).ToExternalChangePacket(session.GameId).Encode(), excludeGameId: null, ct)
            : Task.CompletedTask;

    internal void SyncEquippedStats(ClientSession session)
    {
        if (session.ActiveCharacter is not { } character)
            return;

        var equipped = _inventory.GetByCharacter(character.Id, SqliteInventoryStore.ContainerEquipment);
        int bonusAtkMin = 0;
        int bonusAtkMax = 0;
        int bonusDef = 0;
        int bonusImpact = 0;
        int bonusBalance = 0;
        float itemLevelSum = 0f;
        int itemLevelCount = 0;

        foreach (var gear in equipped)
        {
            var stats = _catalog.FindEquipmentStats((int)gear.ItemId);
            if (stats is not null && (stats.MaxAtk > 0 || stats.Defense > 0 || stats.ItemLevel > 0))
            {
                float enchantMul = 1f + gear.Enchant * 0.03f;
                bonusAtkMin += (int)MathF.Round(stats.MinAtk * enchantMul);
                bonusAtkMax += (int)MathF.Round(stats.MaxAtk * enchantMul);
                bonusDef += (int)MathF.Round(stats.Defense * enchantMul);
                bonusImpact += stats.Impact;
                bonusBalance += stats.Balance;
                if (stats.ItemLevel > 0)
                {
                    itemLevelSum += stats.ItemLevel + gear.Enchant * 2f;
                    itemLevelCount++;
                }
            }
            else if (gear.Slot == 1)
            {
                int atk = 65 + (int)gear.Enchant * 15;
                bonusAtkMin += atk;
                bonusAtkMax += atk;
            }
            else if (gear.Slot is 3 or 4 or 5)
            {
                bonusDef += 25 + (int)gear.Enchant * 8;
            }
        }

        session.Player.BonusAttackMin = bonusAtkMin;
        session.BonusAttack = bonusAtkMax;
        session.BonusDefense = bonusDef;
        session.Player.BonusImpact = bonusImpact;
        session.Player.BonusBalance = bonusBalance;
        session.Player.EquipmentItemLevel = itemLevelCount > 0
            ? itemLevelSum / itemLevelCount
            : FallbackItemLevel(equipped);
    }

    internal static float ComputeEquipmentItemLevel(GameDataCatalog catalog, IReadOnlyList<InventoryItemRecord> equipped)
    {
        float itemLevelSum = 0f;
        int itemLevelCount = 0;
        foreach (var gear in equipped)
        {
            var stats = catalog.FindEquipmentStats((int)gear.ItemId);
            if (stats is not null && stats.ItemLevel > 0)
            {
                itemLevelSum += stats.ItemLevel + gear.Enchant * 2f;
                itemLevelCount++;
            }
        }
        return itemLevelCount > 0 ? itemLevelSum / itemLevelCount : FallbackItemLevel(equipped);
    }

    private static float FallbackItemLevel(IReadOnlyList<InventoryItemRecord> equipped) =>
        equipped.Count == 0 ? 0f : 100f + equipped.Sum(i => 15f + i.Enchant * 5f);

    [PacketHandler(GameOpcode.C_SHOW_ITEM_TOOLTIP_EX, quiet: true)]
    public Task OnShowItemTooltipEx(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || packet.Length < 34)
            return Task.CompletedTask;

        var req = CShowItemTooltipExPacket.Decode(packet);
        var item = _inventory.GetByDbId(character.Id, (long)req.DbId);
        if (item is null)
            return Task.CompletedTask;

        var tooltip = new SShowItemTooltipPacket
        {
            Type = (int)req.Type,
            DbId = (ulong)item.DbId,
            Id = item.ItemId,
            DbId2 = (ulong)item.DbId,
            OwnerId = session.GameId,
            Container = (int)item.Container,
            Pocket = 0,
            Slot = item.Slot,
            AmountTotal = (int)item.Amount,
            Amount = (int)item.Amount,
            Enchant = (int)item.Enchant,
            Soulbound = item.Soulbound,
            SoulboundName = item.Soulbound ? character.Name : string.Empty
        };
        return session.SendPacketAsync(tooltip.Encode(), ct, quiet: true);
    }

    [PacketHandler(GameOpcode.C_REQUEST_USER_ITEMLEVEL_INFO, quiet: true)]
    public Task OnRequestUserItemLevelInfo(ClientSession session, byte[] packet, CancellationToken ct) =>
        SendItemLevelInfoAsync(session, ct);

    public Task SendItemLevelInfoAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return Task.CompletedTask;

        SyncEquippedStats(session);
        float itemLevel = session.Player.EquipmentItemLevel;
        return session.SendPacketAsync(new SUserItemlevelInfoPacket
        {
            ItemLevelInventory = itemLevel,
            ItemLevel = itemLevel
        }.Encode(), ct, quiet: true);
    }

    [PacketHandler(GameOpcode.C_SHOW_ITEMLIST)]
    public Task OnShowItemList(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var request = CShowItemlistPacket.Decode(packet);
        if (request.Pocket != 0 || (uint)request.Container is not (SqliteInventoryStore.ContainerInventory or SqliteInventoryStore.ContainerEquipment))
        {
            Console.WriteLine($"[Session {session.SessionId}] Unsupported inventory request ({request.Container}, {request.Pocket}).");
            return Task.CompletedTask;
        }

        return SendInventoryAsync(session, ct, open: true, requested: request.Requested, requestedContainer: (uint)request.Container);
    }

    [PacketHandler(GameOpcode.C_USE_ITEM)]
    public async Task OnUseItem(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || !session.Alive || packet.Length < 83)
            return;

        var req = CUseItemPacket.Decode(packet);
        uint itemId = req.ItemId;
        ulong dbId = req.DbId;

        int charId = session.ActiveCharacter.Id;

        var item = dbId > 0
            ? _inventory.GetByDbId(charId, (long)dbId)
            : null;
        item ??= _inventory.GetByCharacter(charId, SqliteInventoryStore.ContainerInventory)
            .FirstOrDefault(i => i.ItemId == itemId);

        if (item is null || item.Container != SqliteInventoryStore.ContainerInventory)
        {
            Console.WriteLine($"[Session {session.SessionId}] C_USE_ITEM unresolved (len={packet.Length}, itemId={itemId}, dbId={dbId}).");
            return;
        }

        if (_hooks.OnQuestItemUsed is not null
            && await _hooks.OnQuestItemUsed(session, item.ItemId, ct))
            return;

        if (Array.Exists(session.Config.Gameplay.Companions, rule => rule.ItemId == item.ItemId)
            && _services is not null)
        {
            bool learned = _services.RegisterCompanion(charId, item.ItemId);
            if (learned)
                await SendInventoryAsync(session, ct);
            await session.SendSystemChatAsync(learned ? $"Registered companion #{item.ItemId}. Use !companion {item.ItemId}."
                : "This companion could not be registered.", ct);
            return;
        }

        var useInfo = _catalog.FindItemUseInfo((int)item.ItemId);
        if (item.ItemId == CampfireItemId
            || string.Equals(useInfo?.CombatItemType, "CAMPFIRE", StringComparison.OrdinalIgnoreCase))
        {
            if (!_inventory.ConsumeOrDelete(charId, item.Container, item.Slot, 1))
                return;
            await _worldHandlers.SpawnCampfireAsync(session, ct);
            await SendInventoryAsync(session, ct);
            return;
        }

        if (useInfo?.Category == "quest")
            return;

        if (useInfo is { VehicleId: > 0 })
        {
            if (useInfo.LinkSkillId > 0 && _inventory.LearnSkill(charId, (uint)useInfo.LinkSkillId))
            {
                _inventory.ConsumeOrDelete(charId, item.Container, item.Slot, 1);
                await SendInventoryAsync(session, ct);
                await _worldHandlers.SendSkillListAsync(session, ct);
                await _worldHandlers.MountAsync(session, useInfo.VehicleId, ct);
                await session.SendSystemChatAsync($"Learned {useInfo.Name}! It is now in Skills (K) -> Ride and can be dragged to your hotbar.", ct);
                return;
            }

            uint nextMount = session.MountId == useInfo.VehicleId ? 0u : useInfo.VehicleId;
            await _worldHandlers.MountAsync(session, nextMount, ct);
            await session.SendSystemChatAsync(nextMount == 0
                ? $"Dismounted {useInfo.Name}."
                : $"Mounted {useInfo.Name} (vehicle #{useInfo.VehicleId}).", ct);
            return;
        }

        if (useInfo is not null && (string.Equals(useInfo.CombatItemType, "GET_SERVANT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(useInfo.Category, "servant", StringComparison.OrdinalIgnoreCase)))
        {
            await session.SendSystemChatAsync($"[Inventory] {useInfo.Name}: pet/partner summoning is not implemented yet.", ct);
            return;
        }

        bool isConsumable = item.ItemId is HealthPotionId or ManaPotionId
            || (useInfo is not null && useInfo.Category is "combat" or "cooking");
        if (isConsumable)
        {
            if (!_inventory.ConsumeOrDelete(charId, item.Container, item.Slot, 1))
                return;

            long beforeHp = session.CurrentHp;
            int beforeMp = session.CurrentMp;
            if (item.ItemId == ManaPotionId)
                session.Heal(hpAmount: 0, mpAmount: Math.Max(500, session.MaxMp / 2));
            else if (item.ItemId == HealthPotionId)
                session.Heal(hpAmount: Math.Max(1000, session.MaxHp / 2), mpAmount: 0);
            else
                session.Heal(hpAmount: Math.Max(1000, session.MaxHp / 2), mpAmount: Math.Max(500, session.MaxMp / 2));

            session.PersistProgression();

            if (session.CurrentHp > beforeHp)
            {
                await _world.BroadcastInZoneAsync(session.Space, new SCreatureChangeHpPacket
                {
                    CurHp = session.CurrentHp,
                    MaxHp = session.MaxHp,
                    Diff = session.CurrentHp - beforeHp,
                    Type = 1,
                    Target = session.GameId,
                    Source = session.GameId
                }.Encode(), excludeGameId: null, ct);
            }

            await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
            await _worldHandlers.BroadcastPartyVitalsAsync(session, session.CurrentHp > beforeHp, session.CurrentMp > beforeMp, ct);
            await session.SendPacketAsync(new SPlayerChangeMpPacket
            {
                Current = session.CurrentMp,
                Max = session.MaxMp,
                Diff = session.CurrentMp - beforeMp,
                Type = 1,
                Target = session.GameId,
                Source = session.GameId
            }.Encode(), ct);
            int cooldownSec = _catalog.GetItemCooldownSec((int)item.ItemId, fallbackSec: 10);
            await session.SendPacketAsync(new SStartCooltimeItemPacket { ItemId = item.ItemId, Cooldown = cooldownSec }.Encode(), ct, quiet: true);
            await SendInventoryAsync(session, ct);
            return;
        }

        uint targetSlot = useInfo is null
            ? (_catalog.IsQuestObjectiveItem(item.ItemId) ? 0u : 1u)
            : ResolveEquipmentSlot(useInfo.Category);
        if (targetSlot > 0 && item.Amount == 1 && _inventory.MoveOrSwap(charId, item.Container, item.Slot, SqliteInventoryStore.ContainerEquipment, targetSlot))
        {
            await session.SendPacketAsync(new SEquipItemPacket
            {
                GameId = session.GameId,
                ItemDbId = (ulong)item.DbId
            }.Encode(), ct);
            await SendInventoryAsync(session, ct);
            await BroadcastExternalChangeAsync(session, ct);
            await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
            await SendItemLevelInfoAsync(session, ct);
        }
        else
        {
            string label = useInfo?.Name ?? $"Item #{item.ItemId}";
            await session.SendSystemChatAsync($"[Inventory] Cannot use {label} right now.", ct);
        }
    }

    private static uint ResolveEquipmentSlot(string? category) =>
        (category ?? string.Empty).ToLowerInvariant() switch
        {
            "dual" or "lance" or "twohand" or "axe" or "circle" or "bow" or "staff"
                or "rod" or "chain" or "blaster" or "gauntlet" or "shuriken" or "glaive" => 1,
            "bodycloth" or "bodyleather" or "bodymail" or "bodyrobe" => 3,
            "handcloth" or "handleather" or "handmail" or "handrobe" => 4,
            "feetcloth" or "feetleather" or "feetmail" or "feetrobe" => 5,
            "earring" => 6,
            "ring" => 8,
            "necklace" => 10,
            "underwear" => 11,
            "circlet" or "head" => 12,
            "mask" or "face" => 13,
            "style_hair" => 14,
            "style_face" => 15,
            "style_body" => 17,
            "style_back" => 18,
            "brooch" => 19,
            "belt" => 20,
            "style_foot_print" => 21,
            var s when s.StartsWith("style_", StringComparison.Ordinal) => 16,
            _ => 0
        };

    [PacketHandler(GameOpcode.C_UNEQUIP_ITEM)]
    public async Task OnUnequipItem(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || packet.Length < 36)
            return;

        var req = CUnequipItemPacket.Decode(packet);
        if (req.Pocket != 0)
            return;

        int charId = session.ActiveCharacter.Id;

        var equipped = _inventory.GetBySlot(charId, SqliteInventoryStore.ContainerEquipment, req.ProfileSlot);
        if (equipped is null)
            return;

        uint targetSlot = req.InvenSlot;
        if (targetSlot >= SqliteInventoryStore.MaxInventorySlots)
        {
            var occupied = _inventory.GetByCharacter(charId, SqliteInventoryStore.ContainerInventory)
                .Select(i => i.Slot).ToHashSet();
            uint free = 0;
            while (free < SqliteInventoryStore.MaxInventorySlots && occupied.Contains(free))
                free++;
            if (free >= SqliteInventoryStore.MaxInventorySlots)
                return;
            targetSlot = free;
        }

        if (_inventory.MoveOrSwap(charId, SqliteInventoryStore.ContainerEquipment, req.ProfileSlot,
            SqliteInventoryStore.ContainerInventory, targetSlot, allowSwap: false))
        {
            await session.SendPacketAsync(new SUnequipItemPacket
            {
                GameId = session.GameId,
                ItemDbId = (ulong)equipped.DbId
            }.Encode(), ct);
            await SendInventoryAsync(session, ct);
            await BroadcastExternalChangeAsync(session, ct);
            await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
            await SendItemLevelInfoAsync(session, ct);
        }
    }

    [PacketHandler(GameOpcode.C_MOVE_ITEM)]
    public async Task OnMoveItem(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || packet.Length != 44)
            return;

        var req = CMoveItemPacket.Decode(packet);
        bool validContainer = req.FromContainer is SqliteInventoryStore.ContainerInventory or SqliteInventoryStore.ContainerEquipment
            && req.ToContainer is SqliteInventoryStore.ContainerInventory or SqliteInventoryStore.ContainerEquipment;
        if (req.GameId != session.GameId || !validContainer || req.FromPocket != 0 || req.ToPocket != 0)
            return;

        if (_inventory.MoveOrSwap(character.Id, req.FromContainer, req.FromSlot, req.ToContainer, req.ToSlot))
        {
            bool touchedEquip = req.FromContainer == SqliteInventoryStore.ContainerEquipment
                || req.ToContainer == SqliteInventoryStore.ContainerEquipment;
            await SendInventoryAsync(session, ct, requestedContainer: touchedEquip ? null : req.ToContainer);
            if (touchedEquip)
            {
                await BroadcastExternalChangeAsync(session, ct);
                await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
                await SendItemLevelInfoAsync(session, ct);
            }
        }
    }

    [PacketHandler(GameOpcode.C_APPLY_INVEN_POCKET_SORT)]
    public async Task OnApplyInventorySort(ClientSession session, byte[] packet, CancellationToken ct)
    {
        const int headerSize = 17;
        const int rowSize = 16;
        if (session.ActiveCharacter is not { } character || packet.Length < headerSize)
            return;

        var reader = new PacketReader(packet);
        int count = reader.ReadUInt16();
        int offset = reader.ReadUInt16();
        reader.Position = 12;
        if (count == 0 || count > SqliteInventoryStore.MaxInventorySlots || reader.ReadInt32() != 0)
            return;

        var order = new Dictionary<long, uint>(count);
        for (int i = 0; i < count; i++)
        {
            if (offset < headerSize || offset > packet.Length - rowSize)
                return;
            reader.Position = offset;
            if (reader.ReadUInt16() != offset)
                return;
            offset = reader.ReadUInt16();
            uint slot = reader.ReadUInt32();
            long item = reader.ReadInt64();
            if (!order.TryAdd(item, slot))
                return;
        }

        if (offset == 0 && _inventory.ApplyInventoryOrder(character.Id, order))
            await SendInventoryAsync(session, ct, requestedContainer: SqliteInventoryStore.ContainerInventory);
    }

    [PacketHandler(GameOpcode.C_DEL_ITEM)]
    public async Task OnDeleteItem(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || packet.Length < 32)
            return;

        var req = CDelItemPacket.Decode(packet);
        if (req.Pocket != 0)
            return;

        if (_inventory.ConsumeOrDelete(session.ActiveCharacter.Id, SqliteInventoryStore.ContainerInventory, req.Slot, Math.Max(1, req.Amount)))
        {
            await SendInventoryAsync(session, ct);
        }
    }
}
