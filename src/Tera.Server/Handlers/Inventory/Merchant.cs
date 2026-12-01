// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Tera.Database;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed partial class InventoryHandlers
{
    private const int MerchantContractType = 9;

    private sealed class MerchantSession(int contractId, VendorRule vendor)
    {
        public int ContractId { get; } = contractId;
        public VendorRule Vendor { get; } = vendor;
        public List<(uint ItemId, uint Amount, long UnitPrice)> BuyBasket { get; } = [];
        public List<(uint ItemId, uint Amount, uint Slot, long UnitPrice)> SellBasket { get; } = [];
    }

    private readonly ConcurrentDictionary<long, MerchantSession> _merchantSessions = new();
    private int _nextMerchantContractId = 10_000;

    internal void ClearMerchantSession(ClientSession session) =>
        _merchantSessions.TryRemove(session.SessionId, out _);

    internal async Task<bool> OpenMerchantContractAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || !session.Alive)
            return false;

        var vendor = session.Config.Gameplay.Vendors.FirstOrDefault(v => _worldHandlers.CanTalkToNpc(session, v.Npc));
        if (vendor is null)
            return false;

        int contractId = Interlocked.Increment(ref _nextMerchantContractId);
        var merchant = new MerchantSession(contractId, vendor);
        _merchantSessions[session.SessionId] = merchant;

        await session.SendPacketAsync(new SReplyRequestContractPacket { Type = MerchantContractType }.Encode(), ct);
        await session.SendPacketAsync(new SRequestContractPacket
        {
            SenderName = character.Name,
            RecipientName = string.Empty,
            SenderId = session.GameId,
            RecipientId = 0,
            Type = MerchantContractType,
            Id = contractId,
            ServerId = 2800
        }.Encode(), ct);
        await SendStoreBasketAsync(session, merchant, ct);
        return true;
    }

    [PacketHandler(GameOpcode.C_STORE_BUY_ADD_BASKET)]
    public Task OnStoreBuyAddBasket(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (packet.Length < 32 || session.ActiveCharacter is null || !session.Alive
            || !_merchantSessions.TryGetValue(session.SessionId, out var merchant))
            return Task.CompletedTask;

        var req = CStoreBuyAddBasketPacket.Decode(packet);
        if (req.GameId != session.GameId || req.ContractId != merchant.ContractId || req.Amount == 0)
            return Task.CompletedTask;

        var offer = Array.Find(merchant.Vendor.Offers, item => item.ItemId == req.ItemId && item.BuyPrice > 0);
        if (offer is null)
            return Task.CompletedTask;

        merchant.BuyBasket.Add((req.ItemId, req.Amount, offer.BuyPrice));
        return SendStoreBasketAsync(session, merchant, ct);
    }

    [PacketHandler(GameOpcode.C_STORE_SELL_ADD_BASKET)]
    public Task OnStoreSellAddBasket(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (packet.Length < 40 || session.ActiveCharacter is not { } character || !session.Alive
            || !_merchantSessions.TryGetValue(session.SessionId, out var merchant))
            return Task.CompletedTask;

        var req = CStoreSellAddBasketPacket.Decode(packet);
        if (req.GameId != session.GameId || req.ContractId != merchant.ContractId || req.Amount == 0 || req.Pocket != 0)
            return Task.CompletedTask;

        var item = _inventory.GetBySlot(character.Id, SqliteInventoryStore.ContainerInventory, req.Slot);
        if (item is null || item.ItemId != req.ItemId || item.Amount < req.Amount)
            return Task.CompletedTask;

        var offer = Array.Find(merchant.Vendor.Offers, entry => entry.ItemId == req.ItemId && entry.SellPrice > 0);
        if (offer is null)
            return Task.CompletedTask;

        merchant.SellBasket.Add((req.ItemId, req.Amount, req.Slot, offer.SellPrice));
        return SendStoreBasketAsync(session, merchant, ct);
    }

    [PacketHandler(GameOpcode.C_STORE_COMMIT)]
    public async Task OnStoreCommit(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (packet.Length < 24 || session.ActiveCharacter is not { } character || !session.Alive
            || _services is null || !_merchantSessions.TryGetValue(session.SessionId, out var merchant))
            return;

        var req = CStoreCommitPacket.Decode(packet);
        if (req.GameId != session.GameId || req.ContractId != merchant.ContractId)
            return;

        long? lastBalance = null;
        foreach (var (itemId, amount, slot, unitPrice) in merchant.SellBasket)
        {
            if (_inventory.GetBySlot(character.Id, SqliteInventoryStore.ContainerInventory, slot) is { } item
                && item.ItemId == itemId && item.Amount >= amount
                && _services.Sell(character.Id, item, amount, unitPrice * amount) is { } bal)
            {
                lastBalance = bal;
            }
        }

        foreach (var (itemId, amount, unitPrice) in merchant.BuyBasket)
        {
            if (_services.Exchange(character.Id, [new(itemId, (int)amount)], -unitPrice * amount) is { } bal)
                lastBalance = bal;
        }

        merchant.BuyBasket.Clear();
        merchant.SellBasket.Clear();

        if (lastBalance is { } updatedMoney)
        {
            session.ApplyPersistedProgression(new CharacterProgression(
                session.Level, session.Exp, session.CurrentHp, session.CurrentMp, updatedMoney));
            await SendInventoryAsync(session, ct);
            await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
        }

        await SendStoreBasketAsync(session, merchant, ct);
    }

    private static Task SendStoreBasketAsync(ClientSession session, MerchantSession merchant, CancellationToken ct)
    {
        long cost = merchant.BuyBasket.Sum(entry => entry.UnitPrice * entry.Amount);
        long profit = merchant.SellBasket.Sum(entry => entry.UnitPrice * entry.Amount);
        return session.SendPacketAsync(new SStoreBasketPacket
        {
            GameId = session.GameId,
            ContractId = merchant.ContractId,
            Cost = cost,
            Profit = profit,
            BuyItems = merchant.BuyBasket.Select((entry, i) => new StoreBasketItem
            {
                Index = (uint)i,
                ItemId = entry.ItemId,
                Amount = entry.Amount,
                Price = (uint)Math.Clamp(entry.UnitPrice, 0, uint.MaxValue)
            }).ToArray(),
            SellItems = merchant.SellBasket.Select((entry, i) => new StoreBasketItem
            {
                Index = (uint)i,
                ItemId = entry.ItemId,
                Amount = entry.Amount,
                Price = (uint)Math.Clamp(entry.UnitPrice, 0, uint.MaxValue)
            }).ToArray()
        }.Encode(), ct);
    }
}
