// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Sockets;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Protocol.Generated;

namespace Tera.Server.Handlers;

public sealed partial class WorldHandlers
{
    internal async Task RunNpcSimulationAsync(Func<ClientSession, SpawnedNpc, CancellationToken, Task> attack, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(NpcTickMs));
        int tickCount = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var attacks = new List<(WorldManager.Presence Target, SpawnedNpc Npc)>();
                await _npcUpdates.WaitAsync(ct);
                try
                {
                    await UpdateNpcsAsync(attacks, ct);
                }
                finally
                {
                    _npcUpdates.Release();
                }

                await Task.WhenAll(attacks.Select(hit => RunNpcAttackAsync(hit.Target, hit.Npc, attack, ct)));

                await ExpireTimedWorldEffectsAsync(ct);

                if (++tickCount % 10 == 0)
                    await RegenerateOnlinePlayersAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task ExpireTimedWorldEffectsAsync(CancellationToken ct)
    {
        long now = Environment.TickCount64;
        foreach (var (fireId, info) in _activeBonfires)
        {
            if (now >= info.ExpiresAtMs && _activeBonfires.TryRemove(fireId, out _))
            {
                byte[] despawn = new SDespawnBonfirePacket { GameId = fireId }.Encode();
                await _world.BroadcastInZoneAsync(info.Space, despawn, excludeGameId: null, ct);
            }
        }

        foreach (var session in _world.GetOnlineSessions())
        {
            if (session.Player.ActiveAbnormalities.Count == 0)
                continue;
            try
            {
                await session.RunInWorldAsync(session.ZoneVisit, async () =>
                {
                    List<uint>? expired = null;
                    bool statChanged = false;
                    foreach (var (id, abn) in session.Player.ActiveAbnormalities.ToArray())
                    {
                        if (now >= abn.ExpiresAtMs)
                        {
                            (expired ??= []).Add(id);
                            statChanged |= abn.HasStatModifier;
                            continue;
                        }
                        if (abn.PeriodicHpDelta != 0 && abn.TickIntervalMs > 0 && now >= abn.NextTickAtMs && session.Alive)
                        {
                            session.Player.ActiveAbnormalities[id] = abn with { NextTickAtMs = now + abn.TickIntervalMs };
                            long before = session.CurrentHp;
                            if (abn.PeriodicHpDelta > 0)
                                session.Heal(abn.PeriodicHpDelta, 0);
                            else
                                session.ApplyDamage(-abn.PeriodicHpDelta);
                            long diff = session.CurrentHp - before;
                            if (diff != 0)
                            {
                                byte[] hpPkt = new SCreatureChangeHpPacket
                                {
                                    CurHp = session.CurrentHp,
                                    MaxHp = session.MaxHp,
                                    Diff = diff,
                                    Type = diff > 0 ? 1u : 0u,
                                    Target = session.GameId,
                                    Source = abn.Source,
                                    AbnormalityId = abn.Id
                                }.Encode();
                                await _world.BroadcastInZoneAsync(session.Space, hpPkt, excludeGameId: null, ct);
                                await BroadcastPartyVitalsAsync(session, hpChanged: true, mpChanged: false, ct);
                            }
                        }
                    }
                    if (expired is not null)
                    {
                        foreach (uint id in expired)
                        {
                            session.Player.ActiveAbnormalities.Remove(id);
                            byte[] end = new SAbnormalityEndPacket { Target = session.GameId, Id = id }.Encode();
                            await _world.BroadcastInZoneAsync(session.Space, end, excludeGameId: null, ct);
                        }
                        if (statChanged)
                            await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct, quiet: true);
                    }
                    return true;
                }, false, ct);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                // Ignore disconnecting sessions
            }
        }
    }

    private async Task RegenerateOnlinePlayersAsync(CancellationToken ct)
    {
        long now = Environment.TickCount64;
        foreach (var session in _world.GetOnlineSessions())
        {
            session.TryPersistLocationIfMoved(now);

            if (session.InCombatStance && now - session.LastCombatTimeMs >= 5_000)
            {
                session.InCombatStance = false;
                await _world.BroadcastInZoneAsync(session.Space,
                    new SUserStatusPacket { GameId = session.GameId, Status = 0, BySkill = false }.Encode(),
                    excludeGameId: null, ct);
            }

            if (!session.Alive || (session.CurrentHp >= session.MaxHp && session.CurrentMp >= session.MaxMp))
                continue;

            try
            {
                await session.RunInWorldAsync(session.ZoneVisit, async () =>
                {
                    if (!session.RegenerateVitals(now, out long hpDiff, out int mpDiff))
                        return false;

                    if (hpDiff > 0)
                    {
                        byte[] hpPkt = new SCreatureChangeHpPacket
                        {
                            CurHp = session.CurrentHp,
                            MaxHp = session.MaxHp,
                            Diff = hpDiff,
                            Type = 1,
                            Target = session.GameId,
                            Source = session.GameId
                        }.Encode();
                        await _world.BroadcastInZoneAsync(session.Space, hpPkt, excludeGameId: null, ct);
                    }

                    if (mpDiff > 0)
                    {
                        byte[] mpPkt = new SPlayerChangeMpPacket
                        {
                            Current = session.CurrentMp,
                            Max = session.MaxMp,
                            Diff = mpDiff,
                            Type = 1,
                            Target = session.GameId,
                            Source = session.GameId
                        }.Encode();
                        await session.SendPacketAsync(mpPkt, ct, quiet: true);
                    }

                    await BroadcastPartyVitalsAsync(session, hpDiff > 0, mpDiff > 0, ct);

                    await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct, quiet: true);
                    return true;
                }, false, ct);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
            }
        }
    }

    private async Task RunNpcAttackAsync(WorldManager.Presence presence, SpawnedNpc npc,
        Func<ClientSession, SpawnedNpc, CancellationToken, Task> attack, CancellationToken ct)
    {
        var target = presence.Session;
        try
        {
            await target.RunInWorldAsync(presence.ZoneVisit, async () =>
            {
                if (target.Alive && npc.AggroTargetGameId == target.GameId
                    && InNpcAttackRange(npc, target, GetNpcAttackRange(npc)))
                    await attack(target, npc, ct);
                return true;
            }, false, ct);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // The target disconnected or timed out during the attack.
        }
    }

    private async Task UpdateNpcsAsync(List<(WorldManager.Presence Target, SpawnedNpc Npc)> attacks, CancellationToken ct)
    {
        long now = Environment.TickCount64;
        var changedZones = new HashSet<WorldSpace>();
        await UpdateNpcPerceptionAsync(ct);
        foreach (var npc in _activeNpcs.ToArray())
        {
            if (!npc.Alive)
            {
                if (npc.IsEncounterNpc)
                {
                    _activeNpcs.Remove(npc);
                    if (npc.WorkOrigin is not null)
                        _spatial.RemoveNpc(npc);
                    continue;
                }
                if (now >= npc.RespawnAtMs)
                {
                    _spatial.Move(npc, npc.SpawnX, npc.SpawnY, npc.SpawnZ, npc.SpawnHeading);
                    npc.Restore();
                    _activeNpcs.Remove(npc);
                    changedZones.Add(npc.Space);
                }
                continue;
            }

            var target = _world.FindPresence(npc.AggroTargetGameId);
            if (target is not null && target.Space == npc.Space && target.Session.Alive
                && IsInsideLeash(npc, target.Session))
            {
                if (npc.IsAttacking(now))
                    continue;
                float range = GetNpcAttackRange(npc);
                if (InNpcAttackRange(npc, target.Session, range))
                    attacks.Add((target, npc));
                else if (await MoveNpcAsync(npc, target.Session.X, target.Session.Y, target.Session.Z, Math.Max(0f, range - 1), ct))
                    changedZones.Add(npc.Space);
                continue;
            }

            ulong previousTarget = npc.AggroTargetGameId;
            npc.ClearAggro();
            await SyncNpcAggroTargetAsync(npc, previousTarget, ct);
            if (await MoveNpcAsync(npc, npc.SpawnX, npc.SpawnY, npc.SpawnZ, 0, ct))
                changedZones.Add(npc.Space);
            if (npc.DistanceSqTo(npc.SpawnX, npc.SpawnY, npc.SpawnZ) < 0.01f)
            {
                npc.Restore();
                _activeNpcs.Remove(npc);
                await SendToNpcViewersAsync(npc, [new SNpcStatusPacket { GameId = npc.GameId, HpLevel = npc.ComputeHpLevel(), Status = 0 }.Encode()], ct);
            }
        }

        await UpdateAmbientCrittersAsync(now, changedZones, ct);
        await UpdateCompanionsAsync(changedZones, ct);
        TickEncounterPhases(now, changedZones);

        foreach (WorldSpace zone in changedZones)
            await RefreshZoneNpcsAsync(zone, ct);
    }

    private async Task UpdateNpcPerceptionAsync(CancellationToken ct)
    {
        var observed = new Dictionary<SpawnedNpc, (ClientSession Session, float Distance, bool CanAggro)>();
        foreach (var session in _world.GetOnlineSessions())
        {
            if (!session.Alive)
                continue;
            foreach (ulong gameId in session.VisibleNpcIds)
            {
                var npc = _spatial.FindNpc(gameId);
                if (npc is not { Alive: true, IsHostile: true, AggroTargetGameId: 0 } || npc.Space != session.Space
                    || (_activeNpcs.Contains(npc) && !_alertNpcs.Contains(npc))
                    || (npc.AggroRadius <= 0f && npc.Template.Perception is not { AlertRadius: > 0f }))
                    continue;

                var perception = npc.Template.Perception;
                float distance = npc.DistanceSqTo(session.X, session.Y, session.Z);
                bool canAggro = IsInNpcSight(npc, session, distance, npc.AggroRadius, perception?.ViewAngle ?? 360f);
                if ((!canAggro && !IsInNpcSight(npc, session, distance, perception?.AlertRadius ?? 0f, perception?.AlertAngle ?? 360f))
                    || !IsInsideLeash(npc, session)
                    || !_navigation.CanTravelDirectly(npc.ZoneId, new(npc.X, npc.Y), new(session.X, session.Y)))
                    continue;
                if (!observed.TryGetValue(npc, out var previous) || (canAggro && !previous.CanAggro)
                    || (canAggro == previous.CanAggro && distance < previous.Distance))
                    observed[npc] = (session, distance, canAggro);
            }
        }

        foreach (var npc in _alertNpcs.ToArray())
        {
            if (observed.ContainsKey(npc))
                continue;
            _alertNpcs.Remove(npc);
            if (!npc.Alive || npc.AggroTargetGameId != 0)
                continue;
            npc.AlertTargetGameId = 0;
            await SendNpcPerceptionAsync(npc, npc.SpawnHeading, ct);
        }

        foreach (var (npc, observation) in observed)
        {
            var target = observation.Session;
            short heading = (short)(MathF.Atan2(target.Y - npc.Y, target.X - npc.X) * (32768f / MathF.PI));
            if (observation.CanAggro && (npc.Template.Perception is not { AlertRadius: > 0f } || npc.AlertTargetGameId == target.GameId)
                && npc.TryAggro(target.GameId))
            {
                _alertNpcs.Remove(npc);
                _activeNpcs.Add(npc);
                await SendNpcPerceptionAsync(npc, heading, ct);
                await SyncNpcAggroTargetAsync(npc, previousTarget: 0, ct);
            }
            else if (npc.AlertTargetGameId != target.GameId || Math.Abs((int)unchecked((short)(heading - npc.Heading))) > 512)
            {
                npc.AlertTargetGameId = target.GameId;
                _alertNpcs.Add(npc);
                await SendNpcPerceptionAsync(npc, heading, ct);
            }
        }
    }

    private static bool IsInNpcSight(SpawnedNpc npc, ClientSession session, float distance, float radius, float angle)
    {
        if (radius <= 0f || distance > radius * radius)
            return false;
        if (angle >= 360f || distance < 0.01f)
            return true;
        short heading = (short)(MathF.Atan2(session.Y - npc.Y, session.X - npc.X) * (32768f / MathF.PI));
        return Math.Abs((int)unchecked((short)(heading - npc.Heading))) <= angle * (32768f / 360f);
    }

    private async Task SendNpcPerceptionAsync(SpawnedNpc npc, short heading, CancellationToken ct)
    {
        var packets = new List<byte[]>();
        if (npc.Heading != heading)
        {
            _spatial.Move(npc, npc.X, npc.Y, npc.Z, heading);
            packets.Add(new SNpcLocationPacket
            {
                GameId = npc.GameId, X = npc.X, Y = npc.Y, Z = npc.Z, Heading = heading,
                Speed = NpcWalkSpeed, DestX = npc.X, DestY = npc.Y, DestZ = npc.Z
            }.Encode());
        }
        packets.Add(new SNpcStatusPacket
        {
            GameId = npc.GameId, HpLevel = npc.ComputeHpLevel(), Target = npc.ObservedTargetGameId, Status = npc.Status
        }.Encode());
        await SendToNpcViewersAsync(npc, packets, ct);
    }

    private async Task UpdateAmbientCrittersAsync(long now, HashSet<WorldSpace> changedZones, CancellationToken ct)
    {
        var visited = new HashSet<ulong>();
        foreach (var session in _world.GetOnlineSessions())
        {
            foreach (ulong gameId in session.VisibleNpcIds)
            {
                if (!visited.Add(gameId))
                    continue;

                var npc = _spatial.FindNpc(gameId);
                if (npc is not { Alive: true, IsAmbientCritter: true, AggroTargetGameId: 0 })
                    continue;

                if (npc.RoamTarget is { } destination)
                {
                    if (!await MoveNpcAsync(npc, destination.X, destination.Y, destination.Z, stopRange: 0f, ct, speed: NpcWalkSpeed))
                        npc.RoamTarget = null;
                    else
                        changedZones.Add(npc.Space);
                    continue;
                }

                if (npc.NextRoamCheckMs == 0)
                {
                    npc.NextRoamCheckMs = now + 1000 + Random.Shared.Next(CritterRoamCheckIntervalMs);
                    continue;
                }

                if (now < npc.NextRoamCheckMs)
                    continue;

                npc.NextRoamCheckMs = now + CritterRoamCheckIntervalMs + Random.Shared.Next(-800, 1200);
                double roll = Random.Shared.NextDouble();
                if (roll < 0.45 && npc.PatrolPoints.Length > 0)
                    npc.RoamTarget = npc.PatrolPoints[Random.Shared.Next(npc.PatrolPoints.Length)];
                else if (roll < 0.75)
                {
                    uint motion = Random.Shared.Next(2) == 0 ? 2u : 3u;
                    await SendToNpcViewersAsync(npc, [new SSocialPacket { Target = npc.GameId, Animation = motion }.Encode()], ct);
                }
            }
        }
    }

    private static bool IsInsideLeash(SpawnedNpc npc, ClientSession target)
    {
        float dx = target.X - npc.SpawnX;
        float dy = target.Y - npc.SpawnY;
        float dz = target.Z - npc.SpawnZ;
        float leash = Math.Clamp(npc.Behavior?.LeashRange ?? npc.Template.Perception?.LeashRange ?? 1400f, 20f, 20_000f);
        return dx * dx + dy * dy + dz * dz <= leash * leash;
    }

    private float GetNpcAttackRange(SpawnedNpc npc)
    {
        var skills = _catalog.GetNpcAttackSkills(npc.Template.HuntingZoneId, npc.Template.TemplateId);
        if (skills.Count == 0)
            return npc.AttackRange;

        if (npc.Behavior?.Attacks is { Length: > 0 } choices)
        {
            double hpPercent = npc.CurrentHp * 100.0 / npc.MaxHp;
            return skills.SelectMany(skill => choices.Where(choice => choice.SkillId == skill.SkillId
                && choice.MaxHpPercent >= hpPercent && choice.MaxRange > 0f)
                .Select(choice => Math.Min(npc.AttackRange, Math.Min(choice.MaxRange, skill.AttackRange))))
                .DefaultIfEmpty(npc.AttackRange).Max();
        }

        float range = skills.Max(skill => skill.AttackRange);
        return npc.Behavior is null ? range : Math.Min(range, npc.AttackRange);
    }

    private bool InNpcAttackRange(SpawnedNpc npc, ClientSession target, float range) =>
        npc.DistanceSqTo(target.X, target.Y, target.Z) <= range * range
        && _navigation.CanTravelDirectly(npc.ZoneId, new(npc.X, npc.Y), new(target.X, target.Y));

    private async Task<bool> MoveNpcAsync(SpawnedNpc npc, float targetX, float targetY, float targetZ, float stopRange, CancellationToken ct, short speed = NpcRunSpeed)
    {
        float x = npc.X, y = npc.Y, z = npc.Z;
        var waypoint = _navigation.NextWaypoint(npc.ZoneId, new(x, y), new(targetX, targetY));
        if (waypoint is not { } next)
            return false;
        if (next.X != targetX || next.Y != targetY)
        {
            targetX = next.X;
            targetY = next.Y;
            targetZ = z;
            stopRange = 0f;
        }
        float dx = targetX - x, dy = targetY - y, dz = targetZ - z;
        float distance = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        if (distance <= stopRange + 0.01f)
            return false;

        float travel = MathF.Min(speed * NpcTickMs / 1000f, distance - stopRange) / distance;
        short heading = (short)(MathF.Atan2(dy, dx) * 32768f / MathF.PI);
        _spatial.Move(npc, x + dx * travel, y + dy * travel, z + dz * travel, heading);
        await SendToNpcViewersAsync(npc, [new SNpcLocationPacket
        {
            GameId = npc.GameId, X = x, Y = y, Z = z, Heading = heading, Speed = speed,
            DestX = npc.X, DestY = npc.Y, DestZ = npc.Z
        }.Encode()], ct);
        return true;
    }

}
