// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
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

public sealed partial class InventoryHandlers
{
    private const float LootRange = 450f;
    private readonly ConcurrentDictionary<ulong, DroppedLoot> _drops = new();
    private long _nextDropGameId = 0x0000C000_00000001L;

    public async Task OnMonsterKilledAsync(ClientSession killer, SpawnedNpc npc, CancellationToken ct)
    {
        uint ownerPlayerId = (uint)(killer.ActiveCharacter?.Id ?? 0);
        string ownerName = killer.ActiveCharacter?.Name ?? string.Empty;

        int goldAmount = Math.Max(10, npc.Template.Level * 25 + Random.Shared.Next(5, 35));
        await SpawnDropAsync(npc.ZoneId, GoldItemId, goldAmount, npc.X + 20f, npc.Y, npc.Z, killer.GameId, npc.GameId, ct, ownerPlayerId, ownerName);

        // 50% chance to drop a health or mana potion
        if (Random.Shared.Next(100) < 50)
        {
            uint potionId = Random.Shared.Next(2) == 0 ? HealthPotionId : ManaPotionId;
            await SpawnDropAsync(npc.ZoneId, potionId, 1, npc.X - 20f, npc.Y + 15f, npc.Z, killer.GameId, npc.GameId, ct, ownerPlayerId, ownerName);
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
        CancellationToken ct,
        uint ownerPlayerId = 0,
        string ownerName = "")
    {
        ulong dropId = (ulong)Interlocked.Increment(ref _nextDropGameId);
        var drop = new DroppedLoot(dropId, zoneId, itemId, amount, x, y, z, ownerGameId);
        _drops[dropId] = drop;

        byte[] pkt = new SSpawnDropitemPacket
        {
            Owners = ownerPlayerId > 0 ? [new DropItemOwner { PlayerId = ownerPlayerId }] : [],
            OwnerName = ownerName,
            GameId = dropId,
            X = x,
            Y = y,
            Z = z,
            Item = itemId,
            Amount = amount,
            Expiry = 60000,
            Explode = true,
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

}
