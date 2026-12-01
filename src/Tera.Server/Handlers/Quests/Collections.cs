// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed partial class QuestHandlers
{
    private sealed record VisibleCollection(ulong GameId, int TemplateId, QuestPosition Position, GatheringRule? Gathering);
    private sealed class CollectionAttempt(VisibleCollection node)
    {
        public VisibleCollection Node { get; } = node;
    }

    private const int CollectionDurationMs = 3_000;
    private const float CollectionRange = 350f;
    private long _nextCollectionId = 0x0000D000_00000000;
    private readonly ConcurrentDictionary<long, List<VisibleCollection>> _visibleCollections = new();
    private readonly ConcurrentDictionary<long, CollectionAttempt> _activeCollections = new();

    private async Task SyncCollectionsAsync(ClientSession session, IReadOnlyList<CharacterQuestRecord> active, CancellationToken ct)
    {
        var desired = new Dictionary<(int TemplateId, QuestPosition Position), GatheringRule?>();
        foreach (var quest in active)
        {
            if (_catalog.FindQuest(quest.QuestId)?.FindTask(quest.Step) is not { Kind: QuestTaskKind.Gather } task)
                continue;

            foreach (var goal in task.Objectives)
                if (_catalog.FindQuestCollection(goal.CollectionId) is { } template)
                    foreach (var position in template.Locations.Where(pos => pos.ZoneId == session.CurrentZoneId))
                        desired.TryAdd((template.TemplateId, position), null);
        }
        AddGatheringNodes(session, desired, ct);

        var visible = _visibleCollections.GetOrAdd(session.SessionId, _ => []);
        foreach (var previous in visible.ToArray())
        {
            var key = (previous.TemplateId, previous.Position);
            if (desired.TryGetValue(key, out var gathering) && previous.Gathering == gathering)
            {
                desired.Remove(key);
                continue;
            }

            visible.Remove(previous);
            if (_activeCollections.GetValueOrDefault(session.SessionId)?.Node == previous)
            {
                _activeCollections.TryRemove(session.SessionId, out _);
                await SendCollectionResultAsync(session, previous.GameId, 0, ct);
            }
            await session.SendPacketAsync(new SDespawnCollectionPacket { GameId = previous.GameId }.Encode(), ct);
        }
        foreach (var ((template, pos), gathering) in desired)
        {
            ulong gameId = (ulong)Interlocked.Increment(ref _nextCollectionId);
            visible.Add(new VisibleCollection(gameId, template, pos, gathering));
            await session.SendPacketAsync(new SSpawnCollectionPacket
            {
                GameId = gameId, TemplateId = template, X = pos.X, Y = pos.Y, Z = pos.Z
            }.Encode(), ct);
        }
    }

    private void AddGatheringNodes(ClientSession session,
        Dictionary<(int TemplateId, QuestPosition Position), GatheringRule?> desired, CancellationToken ct)
    {
        var nodes = session.Config.Gameplay.GatheringNodes.Where(node => node.Position.ZoneId == session.CurrentZoneId).ToArray();
        if (nodes.Length == 0 || session.ActiveCharacter is not { } character
            || _inventoryHandlers.GetGatheringCooldowns(character.Id) is not { } cooldowns)
            return;

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long next = long.MaxValue;
        foreach (var node in nodes)
        {
            long ready = cooldowns.GetValueOrDefault(node.Id);
            if (ready > now)
                next = Math.Min(next, ready);
            else if (node.Id > 0 && node.TemplateId > 0 && node.Reward is { ItemId: > 0, Amount: > 0 and <= int.MaxValue }
                && ClientSession.IsWorldPosition(node.Position.X, node.Position.Y, node.Position.Z))
                desired.TryAdd((node.TemplateId, node.Position), node);
        }

        if (next != long.MaxValue && (session.Player.CollectionRefreshAt == 0 || session.Player.CollectionRefreshAt > next))
        {
            session.Player.CollectionRefreshAt = next;
            _ = RefreshGatheringAsync(session, session.ZoneVisit, next, next - now, ct);
        }
    }

    private async Task RefreshGatheringAsync(ClientSession session, int visit, long ready, long delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(3_600_000, delay)), ct);
            await session.RunInWorldAsync(visit, async () =>
            {
                if (session.Player.CollectionRefreshAt != ready || session.ActiveCharacter is not { } character)
                    return false;
                session.Player.CollectionRefreshAt = 0;
                await SyncCollectionsAsync(session, _quests.GetByCharacter(character.Id), ct);
                return true;
            }, false, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Session {session.SessionId}] Gathering refresh failed: {ex.Message}");
        }
    }

    [PacketHandler(GameOpcode.C_COLLECTION_PICKSTART)]
    public async Task OnCollectionPickStart(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (packet.Length != 12)
            return;

        var request = CCollectionPickstartPacket.Decode(packet);
        var node = _visibleCollections.GetValueOrDefault(session.SessionId)?.Find(node => node.GameId == request.GameId);
        if (node is null || !CanGather(session, node))
            return;

        var attempt = new CollectionAttempt(node);
        if (!_activeCollections.TryAdd(session.SessionId, attempt))
            return;

        await session.SendPacketAsync(new SCollectionPickstartPacket
        {
            User = session.GameId, Collection = node.GameId, Duration = CollectionDurationMs
        }.Encode(), ct);
        _ = FinishCollectionAsync(session, session.ZoneVisit, attempt, ct);
    }

    [PacketHandler(GameOpcode.C_COLLECTION_PICKEND)]
    public async Task OnCollectionPickEnd(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (packet.Length != 16 || CCollectionPickendPacket.Decode(packet).Type is not (0 or 1)
            || !_activeCollections.TryRemove(session.SessionId, out var attempt))
            return;

        await SendCollectionResultAsync(session, attempt.Node.GameId, 1, ct);
    }

    private async Task FinishCollectionAsync(ClientSession session, int visit, CollectionAttempt attempt, CancellationToken ct)
    {
        var node = attempt.Node;
        try
        {
            await Task.Delay(CollectionDurationMs, ct);
            await session.RunInWorldAsync(visit, async () =>
            {
                if (!_activeCollections.TryRemove(new KeyValuePair<long, CollectionAttempt>(session.SessionId, attempt)))
                    return false;

                if (!CanGather(session, node))
                    await SendCollectionResultAsync(session, node.GameId, 0, ct);
                else if (node.Gathering is { } gathering && session.ActiveCharacter is { } character)
                {
                    bool gathered = _inventoryHandlers.TryHarvest(character.Id, gathering);
                    await SendCollectionResultAsync(session, node.GameId, gathered ? 3 : 2, ct);
                    if (gathered)
                    {
                        await SyncCollectionsAsync(session, _quests.GetByCharacter(character.Id), ct);
                        await _inventoryHandlers.SendInventoryAsync(session, ct);
                    }
                }
                else
                    await CreditObjectivesAsync(session, QuestTaskKind.Gather, goal => goal.CollectionId == node.TemplateId, ct, node.GameId);
                return true;
            }, false, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Session {session.SessionId}] Collection {node.TemplateId}: {ex.Message}");
        }
    }

    private static bool CanGather(ClientSession session, VisibleCollection node)
    {
        float x = session.X - node.Position.X;
        float y = session.Y - node.Position.Y;
        float z = session.Z - node.Position.Z;
        return session.Alive && session.CurrentZoneId == node.Position.ZoneId
            && x * x + y * y + z * z <= CollectionRange * CollectionRange;
    }

    private static Task SendCollectionResultAsync(ClientSession session, ulong gameId, int result, CancellationToken ct) =>
        session.SendPacketAsync(new SCollectionPickendPacket
        {
            User = session.GameId, Collection = gameId, Type = result
        }.Encode(), ct);
}
