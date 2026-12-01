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

    private IEnumerable<QuestWorkObject> GetTaskWorkObjects(int questId, QuestTaskInfo task)
    {
        foreach (var objective in task.Objectives)
            if (_catalog.FindWorkObject(objective.WorkObjectId) is { } work && work.QuestId == questId
                && task.Id >= work.FirstTask && task.Id <= work.LastTask)
                yield return work;
    }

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

            foreach (var work in GetTaskWorkObjects(quest.QuestId, task))
                foreach (var location in work.Locations.Where(pos => pos.ZoneId == session.CurrentZoneId))
                    desired.Add((work, location));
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
        if (work is not null)
            await PrepareWorkObjectAsync(session, work, ct);
    }

    private async Task PrepareWorkObjectAsync(ClientSession session, VisibleWorkObject work, CancellationToken ct)
    {
        if (work.InUse || !CanUseWorkObject(session, work))
            return;

        work.InUse = true;
        await session.SendPacketAsync(new SSetWorkobjectPacket { GameId = work.GameId, State = 1 }.Encode(), ct);
        await session.SendPacketAsync(new SPrepareWorkobjectPacket
        {
            User = session.GameId,
            WorkObject = work.GameId
        }.Encode(), ct);
        if (work.Template.StartScriptId > 0)
            await session.SendPacketAsync(new SStartActionScriptPacket { GameId = work.GameId, ScriptId = work.Template.StartScriptId }.Encode(), ct);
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

                bool travelReady = work.Template.Destination is { } position
                    ? position.ZoneId > 0 && ClientSession.IsWorldPosition(position.X, position.Y, position.Z)
                    : work.Template.TeleportId == 0;
                bool canFinish = travelReady && CanUseWorkObject(session, work);
                await session.SendPacketAsync(new SPrepareDoneWorkobjectPacket
                {
                    User = session.GameId,
                    WorkObject = work.GameId,
                    Success = canFinish
                }.Encode(), ct);
                if (work.Template.SocialMotionId > 0)
                    await session.SendPacketAsync(new SSocialCancelPacket { Target = session.GameId }.Encode(), ct);

                if (canFinish)
                {
                    if (work.Template.EndScriptId > 0)
                        await session.SendPacketAsync(new SStartActionScriptPacket { GameId = work.GameId, ScriptId = work.Template.EndScriptId }.Encode(), ct);
                    await CreditObjectivesAsync(session, QuestTaskKind.WorkObject,
                        objective => objective.WorkObjectId == work.Template.TemplateId, ct,
                        work: work);
                }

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

    private async Task ApplyWorkOutcomeAsync(ClientSession session, VisibleWorkObject work, CancellationToken ct)
    {
        if (work.Template.Outcomes.Length == 0)
            return;
        float roll = Random.Shared.NextSingle();
        foreach (var outcome in work.Template.Outcomes)
        {
            roll -= outcome.Probability;
            if (roll >= 0f)
                continue;
            await _worldHandlers.ApplyWorkOutcomeAsync(session, work.Template.TemplateId, work.Position, outcome, ct);
            break;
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
