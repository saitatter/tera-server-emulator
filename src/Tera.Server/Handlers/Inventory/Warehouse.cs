// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Database;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed partial class InventoryHandlers
{
    private const int WarehouseContractType = 26;
    private const uint WarehouseSlotCapacity = 72;

    internal async Task<bool> OpenWarehouseContractAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || !session.Alive)
            return false;

        int contractId = Interlocked.Increment(ref _nextMerchantContractId);
        await session.SendPacketAsync(new SRequestContractPacket
        {
            SenderName = session.ActiveCharacter.Name,
            RecipientName = "Banker",
            SenderId = session.GameId,
            RecipientId = 0,
            Type = WarehouseContractType,
            Id = contractId
        }.Encode(), ct);
        await SendWarehouseAsync(session, offset: 0, ct);
        return true;
    }

    [PacketHandler(GameOpcode.C_VIEW_WARE)]
    public Task OnViewWare(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || !session.Alive || packet.Length < 28)
            return Task.CompletedTask;

        var req = CViewWarePacket.Decode(packet);
        return SendWarehouseAsync(session, Math.Max(0, req.Offset), ct);
    }

    [PacketHandler(GameOpcode.C_PUT_WARE_ITEM)]
    public async Task OnPutWareItem(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || !session.Alive || packet.Length < 64)
            return;

        var req = CPutWareItemPacket.Decode(packet);
        if (req.FromPocket != 0 || req.FromSlot < 0)
            return;

        uint targetSlot = req.ToSlot >= 0
            ? (uint)req.ToSlot
            : FindFirstFreeSlot(character.Id, SqliteInventoryStore.ContainerVault, WarehouseSlotCapacity);
        if (targetSlot >= WarehouseSlotCapacity)
            return;

        if (_inventory.MoveOrSwap(character.Id, SqliteInventoryStore.ContainerInventory, (uint)req.FromSlot,
            SqliteInventoryStore.ContainerVault, targetSlot, allowSwap: true))
        {
            await SendInventoryAsync(session, ct, requestedContainer: SqliteInventoryStore.ContainerInventory);
            await SendWarehouseAsync(session, Math.Max(0, req.Offset), ct);
        }
    }

    [PacketHandler(GameOpcode.C_GET_WARE_ITEM)]
    public async Task OnGetWareItem(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || !session.Alive || packet.Length < 64)
            return;

        var req = CGetWareItemPacket.Decode(packet);
        if (req.ToPocket != 0 || req.FromSlot < 0)
            return;

        uint targetSlot = req.ToSlot >= 0
            ? (uint)req.ToSlot
            : FindFirstFreeSlot(character.Id, SqliteInventoryStore.ContainerInventory, SqliteInventoryStore.MaxInventorySlots);
        if (targetSlot >= SqliteInventoryStore.MaxInventorySlots)
            return;

        if (_inventory.MoveOrSwap(character.Id, SqliteInventoryStore.ContainerVault, (uint)req.FromSlot,
            SqliteInventoryStore.ContainerInventory, targetSlot, allowSwap: true))
        {
            await SendInventoryAsync(session, ct, requestedContainer: SqliteInventoryStore.ContainerInventory);
            await SendWarehouseAsync(session, Math.Max(0, req.Offset), ct);
        }
    }

    private Task SendWarehouseAsync(ClientSession session, int offset, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return Task.CompletedTask;

        var items = _inventory.GetByCharacter(character.Id, SqliteInventoryStore.ContainerVault)
            .Select(item => new WareItemEntry
            {
                Id = (int)item.ItemId,
                DbId = (ulong)item.DbId,
                OwnerId = (ulong)character.Id,
                Slot = (int)item.Slot,
                Amount = (int)item.Amount,
                Enchant = (int)item.Enchant,
                SoulboundStatus = item.Soulbound ? 1 : 0
            }).ToArray();

        return session.SendPacketAsync(new SViewWareExPacket
        {
            Items = items,
            GameId = session.GameId,
            Container = (int)SqliteInventoryStore.ContainerVault,
            Action = 0,
            Offset = offset,
            Money = 0,
            Slots = (short)WarehouseSlotCapacity
        }.Encode(), ct);
    }

    private uint FindFirstFreeSlot(int characterId, uint container, uint capacity)
    {
        var used = _inventory.GetByCharacter(characterId, container).Select(i => i.Slot).ToHashSet();
        for (uint slot = 0; slot < capacity; slot++)
        {
            if (!used.Contains(slot))
                return slot;
        }
        return capacity;
    }
}
