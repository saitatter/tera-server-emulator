// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Tera.Database;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

internal sealed record DroppedLoot(
    ulong GameId,
    WorldSpace Space,
    uint ItemId,
    int Amount,
    float X,
    float Y,
    float Z,
    ulong OwnerGameId,
    WorldManager.Presence? PrivateViewer,
    long ReservedUntil);

public sealed partial class InventoryHandlers
{
    private const float LootRange = 450f;
    private readonly ConcurrentDictionary<ulong, DroppedLoot> _drops = new();
    private long _nextDropGameId = 0x0000C000_00000001L;

    public async Task OnMonsterKilledAsync(ClientSession killer, SpawnedNpc npc, CancellationToken ct)
    {
        if (killer.Config.Gameplay.FindNpc(npc.Template.HuntingZoneId, npc.Template.TemplateId)?.Loot is { } entries)
        {
            foreach (var entry in entries)
            {
                if (entry.ItemId == 0 || entry.MinAmount <= 0 || entry.MaxAmount < entry.MinAmount
                    || Random.Shared.Next(10_000) >= entry.ChanceBasisPoints)
                    continue;
                int amount = (int)Random.Shared.NextInt64(entry.MinAmount, (long)entry.MaxAmount + 1);
                await SpawnDropAsync(killer, npc, entry.ItemId, amount, npc.X + 20f, npc.Y, ct);
            }
            return;
        }

        if (npc.IsAmbientCritter)
            return;

        int goldAmount = Math.Max(10, npc.Template.Level * 25 + Random.Shared.Next(5, 35));
        await SpawnDropAsync(killer, npc, GoldItemId, goldAmount, npc.X + 20f, npc.Y, ct);

        // 50% chance to drop a health or mana potion
        if (Random.Shared.Next(100) < 50)
        {
            uint potionId = Random.Shared.Next(2) == 0 ? HealthPotionId : ManaPotionId;
            await SpawnDropAsync(killer, npc, potionId, 1, npc.X - 20f, npc.Y + 15f, ct);
        }
    }

    private async Task SpawnDropAsync(
        ClientSession killer,
        SpawnedNpc npc,
        uint itemId,
        int amount,
        float x,
        float y,
        CancellationToken ct)
    {
        var rules = killer.Config.Gameplay;
        var viewer = rules.PrivateLoot ? _world.FindPresence(killer.GameId) : null;
        if (rules.PrivateLoot && (viewer is null || viewer.Space != npc.Space))
            return;

        int reserveMs = Math.Clamp(rules.LootReservationMs, 0, 60_000);
        ulong dropId = (ulong)Interlocked.Increment(ref _nextDropGameId);
        var drop = new DroppedLoot(dropId, npc.Space, itemId, amount, x, y, npc.Z, killer.GameId, viewer,
            Environment.TickCount64 + reserveMs);
        _drops[dropId] = drop;

        var owner = rules.PrivateLoot || reserveMs > 0 ? killer.ActiveCharacter : null;
        byte[] pkt = new SSpawnDropitemPacket
        {
            Owners = owner is not null ? [new DropItemOwner { PlayerId = (uint)owner.Id }] : [],
            OwnerName = owner?.Name ?? string.Empty,
            GameId = dropId,
            X = x,
            Y = y,
            Z = npc.Z,
            Item = itemId,
            Amount = amount,
            Expiry = 60000,
            Explode = true,
            Source = npc.GameId
        }.Encode();

        _ = ExpireDropAsync(drop);
        await SendToDropViewersAsync(drop, pkt, ct);
    }

    private async Task ExpireDropAsync(DroppedLoot drop)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(60));
            lock (drop)
            {
                if (!_drops.TryRemove(drop.GameId, out _))
                    return;
            }
            await SendDropDespawnAsync(drop, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Inventory] Drop expiry failed: {ex.Message}");
        }
    }

    private Task SendToDropViewersAsync(DroppedLoot drop, byte[] packet, CancellationToken ct) =>
        drop.PrivateViewer is { } viewer
            ? _world.SendToPresenceAsync(viewer, packet, ct)
            : _world.BroadcastInZoneAsync(drop.Space, packet, excludeGameId: null, ct);

    private Task SendDropDespawnAsync(DroppedLoot drop, CancellationToken ct) =>
        SendToDropViewersAsync(drop, new SDespawnDropitemPacket { GameId = drop.GameId }.Encode(), ct);


    [PacketHandler(GameOpcode.C_TRY_LOOT_DROPITEM)]
    public async Task OnTryLootDropItem(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || !session.Alive)
            return;

        var req = CTryLootDropitemPacket.Decode(packet);
        if (!_drops.TryGetValue(req.GameId, out var drop) || drop.Space != session.Space
            || drop.PrivateViewer is { } viewer && (viewer.Session != session || viewer.ZoneVisit != session.ZoneVisit)
            || drop.OwnerGameId != session.GameId && Environment.TickCount64 < drop.ReservedUntil)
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

        await SendToDropViewersAsync(drop, new SLootDropitemPacket
        {
            DropId = drop.GameId,
            LooterId = session.GameId,
            OwnerId = drop.OwnerGameId,
            Success = true
        }.Encode(), ct);
        await SendDropDespawnAsync(drop, ct);
        await session.SendSystemChatAsync(gold
            ? $"Looted {drop.Amount} gold (Total: {session.Money})."
            : $"Looted item #{drop.ItemId} x{drop.Amount}.", ct);
        await SendInventoryAsync(session, ct, requestedContainer: SqliteInventoryStore.ContainerInventory);
    }

}
