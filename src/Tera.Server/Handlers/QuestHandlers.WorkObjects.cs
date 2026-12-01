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
    private sealed record VisibleWorkObject(ulong GameId, QuestWorkObject Template, QuestPosition Position)
    {
        public bool InUse { get; set; }
    }

    private readonly ConcurrentDictionary<long, List<VisibleWorkObject>> _visibleWorkObjects = new();
    private long _nextWorkObjectId = 0x0000E000_00000000;

    internal void ClearQuestObjects(ClientSession session)
    {
        _visibleWorkObjects.TryRemove(session.SessionId, out _);
        _visibleCollections.TryRemove(session.SessionId, out _);
        _activeCollections.TryRemove(session.SessionId, out _);
        _activeQuestAreas.TryRemove(session.SessionId, out _);
    }

    private async Task SyncWorkObjectsAsync(ClientSession session, IReadOnlyList<CharacterQuestRecord> active, CancellationToken ct)
    {
        var desired = new HashSet<(QuestWorkObject Template, QuestPosition Position)>();
        foreach (var quest in active)
        {
            if (_catalog.FindQuest(quest.QuestId)?.FindTask(quest.Step) is not { Kind: QuestTaskKind.WorkObject } task)
                continue;

            foreach (var goal in task.Objectives)
            {
                if (_catalog.FindWorkObject(goal.WorkObjectId) is not { } work || work.QuestId != quest.QuestId
                    || task.Id < work.FirstTask || task.Id > work.LastTask)
                    continue;

                foreach (var location in work.Locations.Where(pos => pos.ZoneId == session.CurrentZoneId))
                    desired.Add((work, location));
            }
        }

        var visible = _visibleWorkObjects.GetOrAdd(session.SessionId, _ => []);
        foreach (var previous in visible.ToArray())
        {
            if (!desired.Remove((previous.Template, previous.Position)))
            {
                visible.Remove(previous);
                await session.SendPacketAsync(new SDespawnWorkobjectPacket { GameId = previous.GameId }.Encode(), ct);
            }
        }
        foreach (var (template, pos) in desired)
        {
            ulong gameId = (ulong)Interlocked.Increment(ref _nextWorkObjectId);
            visible.Add(new VisibleWorkObject(gameId, template, pos));
            await session.SendPacketAsync(new SSpawnWorkobjectPacket
            {
                GameId = gameId, TemplateId = template.TemplateId, X = pos.X, Y = pos.Y, Z = pos.Z
            }.Encode(), ct);
            await session.SendPacketAsync(new SSetWorkobjectPacket { GameId = gameId, State = 2 }.Encode(), ct);
        }
    }

    [PacketHandler(GameOpcode.C_PREPARE_WORKOBJECT)]
    public async Task OnPrepareWorkObject(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CPrepareWorkobjectPacket.Decode(packet);
        var work = FindVisibleWorkObject(session, req.GameId);
        if (work is null || work.InUse || !CanUseWorkObject(session, work))
            return;

        work.InUse = true;
        int durationMs = Math.Clamp(work.Template.PrepareMs, 0, 30_000);
        await session.SendPacketAsync(new SSetWorkobjectPacket { GameId = work.GameId, State = 1 }.Encode(), ct);
        await session.SendPacketAsync(new SPrepareWorkobjectPacket
        {
            GameId = work.GameId,
            Duration = Math.Max(durationMs, 1000)
        }.Encode(), ct);
        await session.SendPacketAsync(new SCollectionPickstartPacket
        {
            User = session.GameId,
            Collection = work.GameId,
            Duration = Math.Max(durationMs, 1000)
        }.Encode(), ct);
        if (work.Template.SocialMotionId > 0)
            await session.SendPacketAsync(new SSocialPacket { Target = session.GameId, Animation = (uint)work.Template.SocialMotionId }.Encode(), ct);
        _ = FinishWorkAsync(session, session.ZoneVisit, work, ct);
    }

    private async Task FinishWorkAsync(ClientSession session, int visit, VisibleWorkObject work, CancellationToken ct)
    {
        try
        {
            await Task.Delay(Math.Clamp(work.Template.PrepareMs, 0, 30_000), ct);
            await session.RunInWorldAsync(visit, async () =>
            {
                if (FindVisibleWorkObject(session, work.GameId) != work)
                    return false;

                await session.SendPacketAsync(new SPrepareDoneWorkobjectPacket { GameId = work.GameId }.Encode(), ct);
                await session.SendPacketAsync(new SCollectionPickendPacket
                {
                    User = session.GameId,
                    Collection = work.GameId,
                    Type = 3
                }.Encode(), ct);
                if (work.Template.SocialMotionId > 0)
                    await session.SendPacketAsync(new SSocialCancelPacket { Target = session.GameId }.Encode(), ct);

                if (CanUseWorkObject(session, work))
                    await CreditObjectivesAsync(session, QuestTaskKind.WorkObject,
                        objective => objective.WorkObjectId == work.Template.TemplateId, ct,
                        destination: work.Template.Destination);

                work.InUse = false;
                if (FindVisibleWorkObject(session, work.GameId) == work)
                    await session.SendPacketAsync(new SSetWorkobjectPacket { GameId = work.GameId, State = 2 }.Encode(), ct);
                return true;
            }, false, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Session {session.SessionId}] Work object {work.Template.TemplateId}: {ex.Message}");
        }
    }

    private VisibleWorkObject? FindVisibleWorkObject(ClientSession session, ulong gameId) =>
        _visibleWorkObjects.GetValueOrDefault(session.SessionId)?.Find(work => work.GameId == gameId);

    private static bool CanUseWorkObject(ClientSession session, VisibleWorkObject work)
    {
        const float interactionRange = 350f;
        float x = session.X - work.Position.X;
        float y = session.Y - work.Position.Y;
        float z = session.Z - work.Position.Z;
        return session.Alive && session.CurrentZoneId == work.Position.ZoneId
            && x * x + y * y + z * z <= interactionRange * interactionRange;
    }
}
