// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Collections.Concurrent;
using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed record DroppedLoot(
    ulong GameId,
    int ZoneId,
    uint ItemId,
    int Amount,
    float X,
    float Y,
    float Z,
    ulong OwnerGameId);

public sealed class InventoryHandlers
{
    public const uint GoldItemId = 20000000;
    public const uint HealthPotionId = 6550;
    public const uint ManaPotionId = 6552;
    public const uint CampfireItemId = 600;
    private const float LootRange = 450f;

    private readonly IInventoryStore _inventory;
    private readonly WorldManager _world;
    private readonly WorldHandlers _worldHandlers;
    private readonly GameDataCatalog _catalog;
    private QuestHandlers? _questHandlers;
    private readonly ConcurrentDictionary<ulong, DroppedLoot> _drops = new();
    private long _nextDropGameId = 0x0000C000_00000001L;

    public InventoryHandlers(IInventoryStore inventory, WorldManager world, WorldHandlers worldHandlers, GameDataCatalog? catalog = null)
    {
        _inventory = inventory;
        _world = world;
        _worldHandlers = worldHandlers;
        _catalog = catalog ?? GameDataCatalog.Empty;
    }

    internal void AttachQuestHandlers(QuestHandlers quests) => _questHandlers = quests;

    public async Task SendInventoryAsync(ClientSession session, CancellationToken ct, bool open = false,
        bool requested = false, uint? requestedContainer = null)
    {
        if (session.ActiveCharacter is null)
            return;

        int charId = session.ActiveCharacter.Id;
        _inventory.EnsureStarterItems(charId);
        SyncEquippedStats(session);
        await session.SendPacketAsync(new SInvenUserdataPacket { GameId = session.GameId }.Encode(), ct);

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

    public async Task OnMonsterKilledAsync(ClientSession killer, SpawnedNpc npc, CancellationToken ct)
    {
        int goldAmount = Math.Max(10, npc.Template.Level * 25 + Random.Shared.Next(5, 35));
        await SpawnDropAsync(npc.ZoneId, GoldItemId, goldAmount, npc.X + 20f, npc.Y, npc.Z, killer.GameId, npc.GameId, ct);

        // 50% chance to drop a health or mana potion
        if (Random.Shared.Next(100) < 50)
        {
            uint potionId = Random.Shared.Next(2) == 0 ? HealthPotionId : ManaPotionId;
            await SpawnDropAsync(npc.ZoneId, potionId, 1, npc.X - 20f, npc.Y + 15f, npc.Z, killer.GameId, npc.GameId, ct);
        }
    }

    public async Task SpawnDropAsync(
        int zoneId,
        uint itemId,
        int amount,
        float x,
        float y,
        float z,
        ulong ownerGameId,
        ulong sourceGameId,
        CancellationToken ct)
    {
        ulong dropId = (ulong)Interlocked.Increment(ref _nextDropGameId);
        var drop = new DroppedLoot(dropId, zoneId, itemId, amount, x, y, z, ownerGameId);
        _drops[dropId] = drop;

        byte[] pkt = new SSpawnDropitemPacket
        {
            GameId = dropId,
            X = x,
            Y = y,
            Z = z,
            Item = itemId,
            Amount = amount,
            Expiry = 60000,
            Source = sourceGameId
        }.Encode();

        _ = ExpireDropAsync(drop, ct);
        await _world.BroadcastInZoneAsync(zoneId, pkt, excludeGameId: null, ct);
    }

    private async Task ExpireDropAsync(DroppedLoot drop, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(60), ct);
            lock (drop)
            {
                if (!_drops.TryRemove(drop.GameId, out _))
                    return;
            }
            await BroadcastDropDespawnAsync(drop, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Inventory] Drop expiry failed: {ex.Message}");
        }
    }

    private Task BroadcastDropDespawnAsync(DroppedLoot drop, CancellationToken ct) =>
        _world.BroadcastInZoneAsync(drop.ZoneId, new SDespawnDropitemPacket { GameId = drop.GameId }.Encode(), excludeGameId: null, ct);

    public async Task<bool> GiveItemAsync(ClientSession session, uint itemId, uint amount, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || _inventory.AddItem(character.Id, itemId, amount) == 0)
            return false;

        await SendInventoryAsync(session, ct);
        return true;
    }

    public IReadOnlyList<uint> GetLearnedSkills(int characterId) => _inventory.GetLearnedSkills(characterId);
    public bool LearnSkill(int characterId, uint skillId) => _inventory.LearnSkill(characterId, skillId);
    public byte[]? GetUserSettings(int characterId) => _inventory.GetUserSettings(characterId);
    public void SaveUserSettings(int characterId, byte[] data) => _inventory.SaveUserSettings(characterId, data);
    public byte[]? GetAccountSettings(string accountName) => _inventory.GetAccountSettings(accountName);
    public void SaveAccountSettings(string accountName, byte[] data) => _inventory.SaveAccountSettings(accountName, data);

    internal void SyncEquippedStats(ClientSession session)
    {
        if (session.ActiveCharacter is not { } character)
            return;

        var equipped = _inventory.GetByCharacter(character.Id, SqliteInventoryStore.ContainerEquipment);
        int bonusAtk = 0;
        int bonusDef = 0;
        foreach (var gear in equipped)
        {
            if (gear.Slot == 1)
                bonusAtk += 65 + (int)gear.Enchant * 15;
            else if (gear.Slot is 3 or 4 or 5)
                bonusDef += 25 + (int)gear.Enchant * 8;
        }
        session.BonusAttack = bonusAtk;
        session.BonusDefense = bonusDef;
    }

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
        if (session.ActiveCharacter is not { } character)
            return Task.CompletedTask;

        var equipped = _inventory.GetByCharacter(character.Id, SqliteInventoryStore.ContainerEquipment);
        float itemLevel = equipped.Count == 0 ? 0f : 100f + equipped.Sum(i => 15f + i.Enchant * 5f);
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

    [PacketHandler(GameOpcode.C_TRY_LOOT_DROPITEM)]
    public async Task OnTryLootDropItem(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || !session.Alive)
            return;

        var req = CTryLootDropitemPacket.Decode(packet);
        if (!_drops.TryGetValue(req.GameId, out var drop) || drop.ZoneId != session.CurrentZoneId)
            return;

        float dx = drop.X - session.X;
        float dy = drop.Y - session.Y;
        float dz = drop.Z - session.Z;
        if (dx * dx + dy * dy + dz * dz > LootRange * LootRange)
            return;

        bool gold = drop.ItemId == GoldItemId;
        lock (drop)
        {
            if (!_drops.ContainsKey(drop.GameId))
                return;

            if (gold)
                session.AddMoney(drop.Amount);
            else if (_inventory.AddItem(character.Id, drop.ItemId, (uint)drop.Amount) == 0)
                return;

            _drops.TryRemove(drop.GameId, out _);
        }

        await BroadcastDropDespawnAsync(drop, ct);
        await session.SendSystemChatAsync(gold
            ? $"Looted {drop.Amount} gold (Total: {session.Money})."
            : $"Looted item #{drop.ItemId} x{drop.Amount}.", ct);
        await SendInventoryAsync(session, ct);
    }

    [PacketHandler(GameOpcode.C_USE_ITEM)]
    public async Task OnUseItem(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || !session.Alive)
            return;

        uint itemId;
        ulong dbId;
        if (packet.Length >= 83)
        {
            // GF 115.02 / TW 100.02 83-byte C_USE_ITEM: ItemId at +20 (0x14), DbId at +24 (0x18)
            itemId = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(20, 4));
            dbId = BinaryPrimitives.ReadUInt64LittleEndian(packet.AsSpan(24, 8));
        }
        else
        {
            var req = CUseItemPacket.Decode(packet);
            itemId = req.ItemId;
            dbId = req.DbId;
        }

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

        if (item.DbId == (long)dbId && item.ItemId == itemId && _questHandlers is not null
            && await _questHandlers.OnQuestItemUsedAsync(session, item.ItemId, ct))
            return;

        if (item.ItemId == CampfireItemId)
        {
            if (!_inventory.ConsumeOrDelete(charId, item.Container, item.Slot, 1))
                return;
            await _worldHandlers.SpawnCampfireAsync(session, ct);
            await SendInventoryAsync(session, ct);
            return;
        }

        var useInfo = _catalog.FindItemUseInfo((int)item.ItemId);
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
                await _world.BroadcastInZoneAsync(session.CurrentZoneId, new SCreatureChangeHpPacket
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
            await session.SendPacketAsync(new SPlayerChangeMpPacket
            {
                Current = session.CurrentMp,
                Max = session.MaxMp,
                Diff = session.CurrentMp - beforeMp,
                Type = 1,
                Target = session.GameId,
                Source = session.GameId
            }.Encode(), ct);
            await session.SendPacketAsync(new SStartCooltimeItemPacket { ItemId = item.ItemId, Cooldown = 10 }.Encode(), ct, quiet: true);
            await SendInventoryAsync(session, ct);
            return;
        }

        uint targetSlot = ResolveEquipmentSlot(useInfo?.Category);
        if (item.Amount == 1 && _inventory.MoveOrSwap(charId, item.Container, item.Slot, SqliteInventoryStore.ContainerEquipment, targetSlot))
        {
            await session.SendPacketAsync(new SEquipItemPacket
            {
                GameId = session.GameId,
                ItemDbId = (ulong)item.DbId
            }.Encode(), ct);
            await SendInventoryAsync(session, ct);
            await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
            await SendItemLevelInfoAsync(session, ct);
        }
        else
        {
            string label = useInfo?.Name ?? $"Item #{item.ItemId}";
            await session.SendSystemChatAsync($"[Inventory] Using {label} is not supported yet.", ct);
        }
    }

    private static uint ResolveEquipmentSlot(string? category) =>
        (category ?? string.Empty).ToLowerInvariant() switch
        {
            "bodycloth" or "bodyleather" or "bodymail" or "bodyrobe" => 3,
            "handcloth" or "handleather" or "handmail" or "handrobe" => 4,
            "feetcloth" or "feetleather" or "feetmail" or "feetrobe" => 5,
            "underwear" => 12,
            "style_hair" => 14,
            "style_face" => 15,
            "style_body" => 17,
            "style_back" => 18,
            "style_foot_print" => 20,
            var s when s.StartsWith("style_", StringComparison.Ordinal) => 16,
            _ => 1
        };

    [PacketHandler(GameOpcode.C_UNEQUIP_ITEM)]
    public async Task OnUnequipItem(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        var req = CUnequipItemPacket.Decode(packet);
        int charId = session.ActiveCharacter.Id;

        var equipped = _inventory.GetBySlot(charId, SqliteInventoryStore.ContainerEquipment, req.ProfileSlot);
        if (equipped is null)
            return;

        if (_inventory.MoveOrSwap(charId, SqliteInventoryStore.ContainerEquipment, req.ProfileSlot,
            SqliteInventoryStore.ContainerInventory, req.InvenSlot, allowSwap: false))
        {
            await session.SendPacketAsync(new SUnequipItemPacket
            {
                GameId = session.GameId,
                ItemDbId = (ulong)equipped.DbId
            }.Encode(), ct);
            await SendInventoryAsync(session, ct);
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
        if (req.GameId != session.GameId
            || req.FromContainer != SqliteInventoryStore.ContainerInventory || req.FromPocket != 0
            || req.ToContainer != SqliteInventoryStore.ContainerInventory || req.ToPocket != 0)
            return;

        if (_inventory.MoveOrSwap(character.Id, req.FromContainer, req.FromSlot, req.ToContainer, req.ToSlot))
            await SendInventoryAsync(session, ct, requestedContainer: req.ToContainer);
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
        if (session.ActiveCharacter is null)
            return;

        var req = CDelItemPacket.Decode(packet);
        if (_inventory.ConsumeOrDelete(session.ActiveCharacter.Id, SqliteInventoryStore.ContainerInventory, req.Slot, Math.Max(1, req.Amount)))
        {
            await SendInventoryAsync(session, ct);
        }
    }
}
