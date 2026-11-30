// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Tera.Database;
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

    private readonly IInventoryStore _inventory;
    private readonly WorldManager _world;
    private readonly WorldHandlers _worldHandlers;
    private readonly ConcurrentDictionary<ulong, DroppedLoot> _drops = new();
    private long _nextDropGameId = 0x0000C000_00000001L;

    public InventoryHandlers(IInventoryStore inventory, WorldManager world, WorldHandlers worldHandlers)
    {
        _inventory = inventory;
        _world = world;
        _worldHandlers = worldHandlers;
    }

    public async Task SendInventoryAsync(ClientSession session, CancellationToken ct, bool open = false, bool requested = false)
    {
        if (session.ActiveCharacter is null)
            return;

        int charId = session.ActiveCharacter.Id;
        _inventory.EnsureStarterItems(charId);

        var invenRecords = _inventory.GetByCharacter(charId, SqliteInventoryStore.ContainerInventory);
        var equipRecords = _inventory.GetByCharacter(charId, SqliteInventoryStore.ContainerEquipment);

        var invenEntries = invenRecords.Select(r => new InventoryItemEntry
        {
            Id = (int)r.ItemId,
            DbId = (ulong)r.DbId,
            OwnerId = session.GameId,
            Slot = r.Slot,
            Amount = (int)r.Amount,
            Enchant = (int)r.Enchant,
            SoulboundStatus = r.Soulbound ? 1 : 0
        }).ToList();

        var equipEntries = equipRecords.Select(r => new InventoryItemEntry
        {
            Id = (int)r.ItemId,
            DbId = (ulong)r.DbId,
            OwnerId = session.GameId,
            Slot = r.Slot,
            Amount = (int)r.Amount,
            Enchant = (int)r.Enchant,
            SoulboundStatus = r.Soulbound ? 1 : 0
        }).ToList();

        await session.SendPacketAsync(new SItemlistPacket
        {
            Items = invenEntries,
            GameId = session.GameId,
            Container = (int)SqliteInventoryStore.ContainerInventory,
            Pocket = 0,
            NumPockets = 1,
            Size = (int)SqliteInventoryStore.MaxInventorySlots,
            Money = Math.Max(0, session.Money),
            LootPriority = 0,
            Open = open,
            Requested = requested,
            First = true,
            More = equipEntries.Count > 0,
            LastInBatch = equipEntries.Count == 0
        }.Encode(), ct);

        if (equipEntries.Count > 0)
        {
            await session.SendPacketAsync(new SItemlistPacket
            {
                Items = equipEntries,
                GameId = session.GameId,
                Container = (int)SqliteInventoryStore.ContainerEquipment,
                Pocket = 0,
                NumPockets = 1,
                Size = 24,
                Money = Math.Max(0, session.Money),
                LootPriority = 0,
                Open = open,
                Requested = requested,
                First = false,
                More = false,
                LastInBatch = true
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

        await _world.BroadcastInZoneAsync(zoneId, pkt, excludeGameId: null, ct);

        // Despawn unclaimed drop after 60 seconds
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(60), CancellationToken.None);
                if (_drops.TryRemove(dropId, out _))
                {
                    await _world.BroadcastInZoneAsync(zoneId, new SDespawnDropitemPacket { GameId = dropId }.Encode(), excludeGameId: null, CancellationToken.None);
                }
            }
            catch
            {
                // Ignore during shutdown
            }
        });
    }

    public async Task GiveItemAsync(ClientSession session, uint itemId, uint amount, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        _inventory.AddItem(session.ActiveCharacter.Id, itemId, amount);
        await SendInventoryAsync(session, ct);
    }

    [PacketHandler(GameOpcode.C_SHOW_ITEMLIST)]
    public Task OnShowItemList(ClientSession session, byte[] packet, CancellationToken ct) =>
        SendInventoryAsync(session, ct, open: true, requested: true);

    [PacketHandler(GameOpcode.C_TRY_LOOT_DROPITEM)]
    public async Task OnTryLootDropItem(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        var req = CTryLootDropitemPacket.Decode(packet);
        if (!_drops.TryRemove(req.GameId, out var drop))
            return;

        await _world.BroadcastInZoneAsync(drop.ZoneId, new SDespawnDropitemPacket { GameId = drop.GameId }.Encode(), excludeGameId: null, ct);

        if (drop.ItemId == GoldItemId)
        {
            session.AddMoney(drop.Amount);
            await session.SendSystemChatAsync($"Looted {drop.Amount} gold (Total: {session.Money}).", ct);
        }
        else
        {
            _inventory.AddItem(session.ActiveCharacter.Id, drop.ItemId, (uint)Math.Max(1, drop.Amount));
            await session.SendSystemChatAsync($"Looted item #{drop.ItemId} x{drop.Amount}.", ct);
        }

        await SendInventoryAsync(session, ct);
    }

    [PacketHandler(GameOpcode.C_USE_ITEM)]
    public async Task OnUseItem(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        var req = CUseItemPacket.Decode(packet);
        int charId = session.ActiveCharacter.Id;

        var item = req.DbId > 0
            ? _inventory.GetByDbId(charId, (long)req.DbId)
            : _inventory.GetByCharacter(charId, SqliteInventoryStore.ContainerInventory).FirstOrDefault(i => i.ItemId == req.ItemId);

        if (item is null)
            return;

        if (item.ItemId == CampfireItemId)
        {
            _inventory.ConsumeOrDelete(charId, item.Container, item.Slot, 1);
            await _worldHandlers.SpawnCampfireAsync(session, ct);
            await SendInventoryAsync(session, ct);
            return;
        }

        if (item.ItemId == HealthPotionId || item.ItemId == ManaPotionId)
        {
            if (item.ItemId == HealthPotionId)
                session.Heal(hpAmount: Math.Max(1000, session.MaxHp / 2), mpAmount: 0);
            else
                session.Heal(hpAmount: 0, mpAmount: Math.Max(500, session.MaxMp / 2));

            _inventory.ConsumeOrDelete(charId, item.Container, item.Slot, 1);
            session.PersistProgression();

            await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
            await session.SendPacketAsync(new SPlayerChangeMpPacket
            {
                Current = session.CurrentMp,
                Max = session.MaxMp,
                Target = session.GameId,
                Source = session.GameId
            }.Encode(), ct);
            await SendInventoryAsync(session, ct);
            return;
        }

        // Non-potion item: equip into equipment container (slot 1 = weapon default)
        uint targetEquipSlot = 1;
        if (_inventory.MoveOrSwap(charId, item.Container, item.Slot, SqliteInventoryStore.ContainerEquipment, targetEquipSlot))
        {
            await _world.BroadcastInZoneAsync(session.CurrentZoneId, new SEquipItemPacket
            {
                GameId = session.GameId,
                Slot = targetEquipSlot,
                ItemId = item.ItemId,
                Enchant = item.Enchant
            }.Encode(), excludeGameId: null, ct);
            await SendInventoryAsync(session, ct);
        }
    }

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

        if (_inventory.MoveOrSwap(charId, SqliteInventoryStore.ContainerEquipment, req.ProfileSlot, SqliteInventoryStore.ContainerInventory, req.InvenSlot))
        {
            await _world.BroadcastInZoneAsync(session.CurrentZoneId, new SUnequipItemPacket
            {
                GameId = session.GameId,
                Slot = req.ProfileSlot,
                ItemId = equipped.ItemId
            }.Encode(), excludeGameId: null, ct);
            await SendInventoryAsync(session, ct);
        }
    }

    [PacketHandler(GameOpcode.C_MOVE_ITEM)]
    public async Task OnMoveItem(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        var req = CMoveItemPacket.Decode(packet);
        if (_inventory.MoveOrSwap(session.ActiveCharacter.Id, SqliteInventoryStore.ContainerInventory, req.FromSlot, SqliteInventoryStore.ContainerInventory, req.ToSlot))
        {
            await SendInventoryAsync(session, ct);
        }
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
