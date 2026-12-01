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
    private sealed record VisibleCollection(ulong GameId, int TemplateId, QuestPosition Position);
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
        var desired = new HashSet<(int TemplateId, QuestPosition Position)>();
        foreach (var quest in active)
        {
            if (_catalog.FindQuest(quest.QuestId)?.FindTask(quest.Step) is not { Kind: QuestTaskKind.Gather } task)
                continue;

            foreach (var goal in task.Objectives)
                if (_catalog.FindQuestCollection(goal.CollectionId) is { } template)
                    foreach (var position in template.Locations.Where(pos => pos.ZoneId == session.CurrentZoneId))
                        desired.Add((template.TemplateId, position));
        }

        var visible = _visibleCollections.GetOrAdd(session.SessionId, _ => []);
        foreach (var previous in visible.ToArray())
        {
            if (desired.Remove((previous.TemplateId, previous.Position)))
                continue;

            visible.Remove(previous);
            if (_activeCollections.GetValueOrDefault(session.SessionId)?.Node == previous)
            {
                _activeCollections.TryRemove(session.SessionId, out _);
                await SendCollectionResultAsync(session, previous.GameId, 0, ct);
            }
            await session.SendPacketAsync(new SDespawnCollectionPacket { GameId = previous.GameId }.Encode(), ct);
        }
        foreach (var (template, pos) in desired)
        {
            ulong gameId = (ulong)Interlocked.Increment(ref _nextCollectionId);
            visible.Add(new VisibleCollection(gameId, template, pos));
            await session.SendPacketAsync(new SSpawnCollectionPacket
            {
                GameId = gameId, TemplateId = template, X = pos.X, Y = pos.Y, Z = pos.Z
            }.Encode(), ct);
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

                if (CanGather(session, node))
                    await CreditObjectivesAsync(session, QuestTaskKind.Gather, goal => goal.CollectionId == node.TemplateId, ct, node.GameId);
                else
                    await SendCollectionResultAsync(session, node.GameId, 0, ct);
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
