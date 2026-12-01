// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Tera.Database;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed partial class InventoryHandlers
{
    private const int EnchantContractType = 88;
    private readonly ConcurrentDictionary<long, (int ContractId, long ItemDbId)> _enchantSessions = new();

    internal async Task<bool> OpenEnchantContractAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || !session.Alive)
            return false;

        int contractId = Interlocked.Increment(ref _nextMerchantContractId);
        _enchantSessions[session.SessionId] = (contractId, 0);
        await session.SendPacketAsync(new SRequestContractPacket
        {
            SenderName = session.ActiveCharacter.Name,
            RecipientName = string.Empty,
            SenderId = session.GameId,
            RecipientId = 0,
            Type = EnchantContractType,
            Id = contractId
        }.Encode(), ct);
        return true;
    }

    internal void ClearEnchantSession(ClientSession session) =>
        _enchantSessions.TryRemove(session.SessionId, out _);

    [PacketHandler(GameOpcode.C_REGISTER_ENCHANT_ITEM)]
    public Task OnRegisterEnchantItem(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || !session.Alive || packet.Length < 28)
            return Task.CompletedTask;

        var req = CRegisterEnchantItemPacket.Decode(packet);
        if (!_enchantSessions.TryGetValue(session.SessionId, out var state) || state.ContractId != req.ContractId)
            return Task.CompletedTask;

        _enchantSessions[session.SessionId] = (req.ContractId, (long)req.DbId);
        return Task.CompletedTask;
    }

    [PacketHandler(GameOpcode.C_REQUEST_ENCHANT)]
    public async Task OnRequestEnchant(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || !session.Alive || packet.Length < 20)
            return;

        var req = CRequestEnchantPacket.Decode(packet);
        if (!_enchantSessions.TryGetValue(session.SessionId, out var state) || state.ContractId != req.ContractId)
            return;

        long targetDbId = req.DbId != 0 ? (long)req.DbId : state.ItemDbId;
        var item = _inventory.GetByDbId(character.Id, targetDbId);
        if (item is null || item.CharacterId != character.Id || item.Enchant >= 15 || _services is null)
            return;

        var rule = Array.Find(session.Config.Gameplay.Upgrades, u => u.ItemId == item.ItemId);
        if (rule is not null && item.Enchant >= rule.MaximumLevel)
        {
            await session.SendSystemChatAsync("This item has reached its maximum enchantment level.", ct);
            return;
        }

        long cost = rule?.Cost ?? 0;
        var material = rule is { MaterialId: > 0, MaterialAmount: > 0 }
            ? new QuestInventoryChange(rule.MaterialId, -rule.MaterialAmount)
            : new QuestInventoryChange(item.ItemId, 0);

        if (cost > 0 && session.Money < cost)
        {
            await session.SendSystemChatAsync($"Need {cost} copper to enchant this item.", ct);
            return;
        }

        long? newBalance = _services.Upgrade(character.Id, item, material, cost);
        if (newBalance is null)
        {
            await session.SendSystemChatAsync("Missing required enchantment materials.", ct);
            return;
        }

        session.ApplyPersistedProgression(new CharacterProgression(session.Level, session.Exp, session.CurrentHp, session.CurrentMp, newBalance.Value));
        await SendInventoryAsync(session, ct);
        await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
        if (item.Container == SqliteInventoryStore.ContainerEquipment)
            await BroadcastExternalChangeAsync(session, ct);
        await session.SendSystemChatAsync($"Enchanted item #{item.ItemId} to +{item.Enchant + 1}!", ct);
    }
}
