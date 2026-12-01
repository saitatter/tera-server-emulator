// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Sockets;
using Tera.DataCenter;
using Tera.Protocol.Generated;

namespace Tera.Server.Handlers;

public sealed partial class WorldHandlers
{
    private const float InteractionRange = 450f;
    private const short NpcWalkSpeed = 60;
    private const short NpcRunSpeed = 120;
    private const int NpcTickMs = 200;
    private const int CritterRoamCheckIntervalMs = 5000;
    private readonly SemaphoreSlim _npcUpdates = new(1, 1);
    private readonly HashSet<SpawnedNpc> _activeNpcs = [];

    internal async Task RemoveInstanceAsync(WorldSpace space)
    {
        if (!space.IsPrivate)
            return;
        await _npcUpdates.WaitAsync();
        try
        {
            _activeNpcs.RemoveWhere(npc => npc.Space == space);
            _encounterPhases.Remove(space);
            _spatial.RemoveInstance(space);
        }
        finally
        {
            _npcUpdates.Release();
        }
    }

    internal readonly record struct NpcHit(long RemainingHp, long AppliedDamage, bool Killed);
    internal sealed record QuestSpawnRequest(QuestNpc Npc, int DesiredCount, QuestPosition? PreferredPosition);

    internal SpawnedNpc? GetInteractableNpc(ClientSession session, ulong gameId)
    {
        var npc = _spatial.FindNpc(gameId);
        return session.Alive && npc is { Alive: true, IsCompanion: false } && npc.Space == session.Space
            && npc.DistanceSqTo(session.X, session.Y, session.Z) <= InteractionRange * InteractionRange
            && (_hooks.IsNpcVisible?.Invoke(session, npc.Template) ?? true)
            ? npc : null;
    }

    internal bool CanTalkToNpc(ClientSession session, QuestNpc target) =>
        _spatial.QueryNearby(session.Space, session.X, session.Y, InteractionRange, maxCount: int.MaxValue)
            .Any(npc => npc.Template.HuntingZoneId == target.HuntingZoneId && npc.Template.TemplateId == target.TemplateId
                && GetInteractableNpc(session, npc.GameId) is not null);

    internal IReadOnlyList<SpawnedNpc> FindCombatTargets(ClientSession session, float x, float y, float z, ulong target,
        PlayerSkillInfo? skill = null, short heading = 0, SkillArea[]? areas = null)
    {
        const float targetedRange = 850f;
        if (target != 0)
        {
            var npc = _spatial.FindNpc(target);
            return npc is { Alive: true, CanBeAttacked: true } && npc.Space == session.Space
                && (areas is { Length: > 0 } ? areas.Any(area => area.Contains(x, y, z, heading, npc.X, npc.Y, npc.Z))
                    : npc.DistanceSqTo(x, y, z) <= targetedRange * targetedRange) ? [npc] : [];
        }

        if (areas is { Length: > 0 })
        {
            float radius = areas.Max(area => MathF.Abs(area.Offset) + area.Radius);
            var nearby = _spatial.QueryNearby(session.Space, x, y, radius, maxCount: int.MaxValue)
                .Where(npc => npc.CanBeAttacked && session.VisibleNpcIds.Contains(npc.GameId)).ToArray();
            var selected = areas.SelectMany(area => nearby
                .Where(npc => area.Contains(x, y, z, heading, npc.X, npc.Y, npc.Z))
                .Take(area.MaxTargets > 0 ? area.MaxTargets : 6)).ToHashSet();
            int impactLimit = areas.Any(area => area.MaxTargets > 0) ? int.MaxValue : 6;
            return nearby.Where(selected.Contains).Take(impactLimit).ToArray();
        }

        float baseRadius = skill is { AttackRange: > 0f } ? skill.AttackRange : 180f;
        float effectiveRadius = Math.Clamp(baseRadius + 65f, 110f, 550f);
        float offset = skill?.OffsetDistance ?? 0f;
        float headingRad = heading * (MathF.PI / 32768f);
        float centerX = x + MathF.Cos(headingRad) * offset;
        float centerY = y + MathF.Sin(headingRad) * offset;
        float coneHalfRad = skill is { AttackAngle: > 0f and < 350f }
            ? Math.Clamp((skill.AttackAngle * 0.5f + 25f) * (MathF.PI / 180f), 0.35f, MathF.PI)
            : MathF.PI;

        float radiusSq = effectiveRadius * effectiveRadius;
        return _spatial.QueryNearby(session.Space, centerX, centerY, effectiveRadius, maxCount: int.MaxValue)
            .Where(npc =>
            {
                if (!npc.CanBeAttacked)
                    return false;
                float dx = npc.X - centerX;
                float dy = npc.Y - centerY;
                float dz = npc.Z - z;
                float distSq = dx * dx + dy * dy + dz * dz;
                if (distSq > radiusSq)
                    return false;
                if (coneHalfRad >= MathF.PI - 0.01f || dx * dx + dy * dy <= 85f * 85f)
                    return true;
                float angleToNpc = MathF.Atan2(dy, dx);
                float delta = MathF.Abs(MathF.Atan2(MathF.Sin(angleToNpc - headingRad), MathF.Cos(angleToNpc - headingRad)));
                return delta <= coneHalfRad;
            })
            .OrderBy(npc => npc.DistanceSqTo(centerX, centerY, z)).Take(6).ToArray();
    }

    internal SpawnedNpc? GetProjectileAimTarget(ClientSession caster, ulong gameId, float range)
    {
        var npc = _spatial.FindNpc(gameId);
        return npc is { Alive: true, CanBeAttacked: true } && npc.Space == caster.Space
            && caster.VisibleNpcIds.Contains(gameId) && npc.DistanceSqTo(caster.X, caster.Y, caster.Z) <= range * range
            ? npc : null;
    }

    internal bool TryUpdateActionPosition(ClientSession session, float x, float y, float z, short heading) =>
        ClientSession.IsWorldPosition(x, y, z)
        && _navigation.CanTravelDirectly(session.CurrentZoneId, new(session.X, session.Y), new(x, y))
        && session.UpdatePosition(x, y, z, heading);

    internal SpawnedNpc? FindProjectileTarget(ClientSession caster, System.Numerics.Vector3 origin,
        System.Numerics.Vector3 destination, float radius)
    {
        var direction = destination - origin;
        float distanceSquared = direction.LengthSquared();
        if (distanceSquared < 0.0001f)
            return null;

        float maxRange = MathF.Sqrt(distanceSquared) + radius + 180f;
        return _spatial.QueryNearby(caster.Space, origin.X, origin.Y, maxRange, maxCount: int.MaxValue)
            .Where(npc => npc.CanBeAttacked && caster.VisibleNpcIds.Contains(npc.GameId)
                && _navigation.CanTravelDirectly(npc.ZoneId, new(origin.X, origin.Y), new(npc.X, npc.Y)))
            .Select(npc =>
            {
                float scale = Math.Clamp(npc.Template.Scale, 0.5f, 4.0f);
                float hitRadius = radius + MathF.Max(35f, 55f * scale);
                float maxHeight = 180f * MathF.Max(1f, scale);

                // Match TERA's vertical HitCylinder: project onto XY segment and check Z separately so tall/large
                // bosses (e.g. Varkas at scale 1.6) and sloped terrain don't fail a ground-level sphere check.
                float dx = direction.X;
                float dy = direction.Y;
                float xyLenSq = dx * dx + dy * dy;
                float fraction = xyLenSq > 0.0001f
                    ? ((npc.X - origin.X) * dx + (npc.Y - origin.Y) * dy) / xyLenSq
                    : 0f;
                float clamped = Math.Clamp(fraction, 0f, 1f);
                float projX = origin.X + dx * clamped;
                float projY = origin.Y + dy * clamped;
                float projZ = origin.Z + direction.Z * clamped;
                float xyDistSq = (npc.X - projX) * (npc.X - projX) + (npc.Y - projY) * (npc.Y - projY);
                float zDiff = MathF.Abs(npc.Z - projZ);
                return (Npc: npc, Fraction: fraction, XyDistSq: xyDistSq, HitRadiusSq: hitRadius * hitRadius, ZDiff: zDiff, MaxHeight: maxHeight);
            })
            .Where(hit => hit.Fraction is >= -0.05f and <= 1.05f && hit.XyDistSq <= hit.HitRadiusSq && hit.ZDiff <= hit.MaxHeight)
            .OrderBy(hit => hit.Fraction).Select(hit => hit.Npc).FirstOrDefault();
    }

    internal async Task<NpcHit?> HitNpcAsync(ClientSession caster, SpawnedNpc npc, long damage,
        Func<NpcHit, IReadOnlyList<byte[]>> buildPackets, CancellationToken ct)
    {
        await _npcUpdates.WaitAsync(ct);
        try
        {
            if (!npc.Alive || !npc.CanBeAttacked || npc.Space != caster.Space || !caster.VisibleNpcIds.Contains(npc.GameId))
                return null;

            long previousHp = npc.CurrentHp;
            var (hp, killed, _) = npc.ApplyDamage(damage, caster.GameId);
            if (killed || npc.IsHostile)
                _activeNpcs.Add(npc);
            var hit = new NpcHit(hp, previousHp - hp, killed);
            if (killed)
                npc.RespawnAtMs = Environment.TickCount64 + Math.Max(0,
                    npc.Behavior?.RespawnMs ?? (npc.IsAmbientCritter ? 10_000 : caster.Config.NpcRespawnDelayMs));
            await SendNpcHealthAsync(caster, npc, hit.RemainingHp, ct);
            await SendToNpcViewersAsync(npc, buildPackets(hit), ct, despawn: killed);
            return hit;
        }
        finally
        {
            _npcUpdates.Release();
        }
    }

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
        AcquireAggro();
        foreach (var npc in _activeNpcs.ToArray())
        {
            if (!npc.Alive)
            {
                if (npc.IsEncounterNpc)
                {
                    _activeNpcs.Remove(npc);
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

            npc.ClearAggro();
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

    private void AcquireAggro()
    {
        foreach (var session in _world.GetOnlineSessions())
        {
            if (!session.Alive)
                continue;
            foreach (ulong gameId in session.VisibleNpcIds)
            {
                var npc = _spatial.FindNpc(gameId);
                if (npc is { Alive: true, IsHostile: true, AggroTargetGameId: 0, Behavior.AggroRange: > 0f } && IsInsideLeash(npc, session)
                    && npc.DistanceSqTo(session.X, session.Y, session.Z) <= npc.Behavior.AggroRange * npc.Behavior.AggroRange
                    && npc.TryAggro(session.GameId))
                    _activeNpcs.Add(npc);
            }
        }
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
        float leash = Math.Clamp(npc.Behavior?.LeashRange ?? 1400f, 20f, 20_000f);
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

    private async Task SendToNpcViewersAsync(SpawnedNpc npc, IReadOnlyList<byte[]> packets, CancellationToken ct, bool despawn = false)
    {
        var viewers = _world.GetZone(npc.Space).Where(p => p.Session.VisibleNpcIds.Contains(npc.GameId)).ToArray();
        if (despawn)
            foreach (var viewer in viewers)
            {
                viewer.Session.VisibleNpcIds.Remove(npc.GameId);
                viewer.Session.VisibleQuestMarkers.Remove(npc.GameId);
            }

        await Task.WhenAll(viewers.Select(async viewer =>
        {
            foreach (var packet in packets)
                await _world.SendToPresenceAsync(viewer, packet, ct, quiet: true);
        }));
    }

    private async Task<int> EnterNpcVisibilityAsync(ClientSession session, CancellationToken ct)
    {
        await _npcUpdates.WaitAsync(ct);
        try
        {
            session.VisibleNpcIds.Clear();
            session.VisibleQuestMarkers.Clear();
            int spawned = await SyncNearbyNpcsAsync(session, session.Space,
                packet => session.SendPacketAsync(packet, ct, quiet: true));
            await _world.PublishAsync(session, BuildSpawnUserPacket, ct);
            return spawned;
        }
        finally
        {
            _npcUpdates.Release();
        }
    }

    internal async Task RefreshQuestMarkersAsync(ClientSession session, CancellationToken ct)
    {
        await _npcUpdates.WaitAsync(ct);
        try
        {
            if (_hooks.GetNpcQuestMarkers is null || _world.FindPresence(session.GameId) is not { } presence)
                return;

            await SyncNearbyNpcsAsync(presence, ct);
            var npcs = session.VisibleNpcIds.Select(_spatial.FindNpc).OfType<SpawnedNpc>().ToArray();
            var markers = _hooks.GetNpcQuestMarkers(session, npcs);
            foreach (var npc in npcs)
            {
                short marker = npc.IsCompanion ? (short)0
                    : markers.GetValueOrDefault(new QuestNpc(npc.Template.HuntingZoneId, npc.Template.TemplateId));
                await UpdateQuestMarkerAsync(session, npc, marker,
                    packet => _world.SendToPresenceAsync(presence, packet, ct, quiet: true));
            }
        }
        finally
        {
            _npcUpdates.Release();
        }
    }

    private async Task RefreshNpcVisibilityAsync(ClientSession session, CancellationToken ct)
    {
        await _npcUpdates.WaitAsync(ct);
        try
        {
            float dx = session.X - session.LastAoiX, dy = session.Y - session.LastAoiY;
            if (dx * dx + dy * dy >= 400f * 400f && _world.FindPresence(session.GameId) is { } presence)
                await SyncNearbyNpcsAsync(presence, ct);
        }
        finally
        {
            _npcUpdates.Release();
        }
    }

    public async Task SpawnNpcNearPlayerAsync(ClientSession session, NpcTemplateInfo npc, float offsetX, float offsetY, CancellationToken ct)
    {
        await _npcUpdates.WaitAsync(ct);
        try
        {
            _spatial.AddNpc(session.Space, npc, session.X + offsetX, session.Y + offsetY, session.Z, session.Heading);
            await RefreshZoneNpcsAsync(session.Space, ct);
        }
        finally
        {
            _npcUpdates.Release();
        }
    }

    internal async Task EnsureQuestTargetsSpawnedAsync(
        ClientSession session,
        IReadOnlyList<QuestSpawnRequest> requests,
        CancellationToken ct)
    {
        if (requests.Count == 0)
            return;

        bool spawnedAny = false;
        await _npcUpdates.WaitAsync(ct);
        try
        {
            WorldSpace space = session.Space;
            int zoneId = space.ZoneId;
            foreach (var req in requests)
            {
                if (!_catalog.TryGetNpc(req.Npc.HuntingZoneId, req.Npc.TemplateId, out var template) || template is null)
                    continue;

                if (req.PreferredPosition is { } pos && pos.ZoneId != zoneId)
                    continue;
                if (space.IsPrivate && _catalog.IsEncounterTemplate(zoneId, req.Npc))
                    continue;

                // Never duplicate NPCs/monsters that already have static DataCenter spawns in this zone.
                if (_catalog.GetSpawnsForNpc(req.Npc).Any(sp => sp.ContinentId == zoneId))
                    continue;

                float anchorX = req.PreferredPosition?.X ?? session.X;
                float anchorY = req.PreferredPosition?.Y ?? session.Y;
                float anchorZ = req.PreferredPosition?.Z ?? session.Z;

                const float checkRadius = 1400f;
                int existing = _spatial.QueryNearby(space, anchorX, anchorY, checkRadius, maxCount: int.MaxValue)
                    .Count(n => n.Alive
                        && n.Template.HuntingZoneId == template.HuntingZoneId
                        && n.Template.TemplateId == template.TemplateId);

                int needed = Math.Clamp(req.DesiredCount, 1, 5) - existing;
                if (needed <= 0)
                    continue;

                for (int i = 0; i < needed; i++)
                {
                    float offsetX = 0f;
                    float offsetY = 0f;
                    if (needed > 1 || existing > 0)
                    {
                        float angle = (existing + i) * 2.3999632f;
                        float dist = template.IsVillager ? 60f : 140f + ((existing + i) % 3) * 80f;
                        offsetX = MathF.Cos(angle) * dist;
                        offsetY = MathF.Sin(angle) * dist;
                    }
                    else if (req.PreferredPosition is null)
                    {
                        offsetX = 160f;
                    }

                    _spatial.AddNpc(space, template, anchorX + offsetX, anchorY + offsetY, anchorZ, session.Heading);
                    spawnedAny = true;
                }

                Console.WriteLine($"[Session {session.SessionId}] Dynamically spawned {needed}x quest target {template.HuntingZoneId}:{template.TemplateId} ('{template.Name}') in zone {zoneId} near ({anchorX:F0}, {anchorY:F0}, {anchorZ:F0}).");
            }

            if (spawnedAny)
                await RefreshZoneNpcsAsync(space, ct);
        }
        finally
        {
            _npcUpdates.Release();
        }
    }

    private Task RefreshZoneNpcsAsync(WorldSpace space, CancellationToken ct) =>
        Task.WhenAll(_world.GetZone(space).Select(presence => SyncNearbyNpcsAsync(presence, ct)));

    private Task<int> SyncNearbyNpcsAsync(WorldManager.Presence presence, CancellationToken ct) =>
        SyncNearbyNpcsAsync(presence.Session, presence.Space, packet => _world.SendToPresenceAsync(presence, packet, ct, quiet: true));

    private async Task<int> SyncNearbyNpcsAsync(ClientSession session, WorldSpace space, Func<byte[], Task> send)
    {
        session.LastAoiX = session.X;
        session.LastAoiY = session.Y;
        var isVisible = _hooks.CreateNpcVisibilityFilter?.Invoke(session);
        var nearby = _spatial.QueryNearby(space, session.LastAoiX, session.LastAoiY, radius: 5500f, maxCount: 65);
        if (isVisible is not null)
            nearby = nearby.Where(isVisible).ToArray();
        var desired = nearby.Select(npc => npc.GameId).ToHashSet();
        foreach (ulong gameId in session.VisibleNpcIds.Where(id => !desired.Contains(id)).ToArray())
        {
            session.VisibleNpcIds.Remove(gameId);
            session.VisibleQuestMarkers.Remove(gameId);
            await send(new SDespawnNpcPacket { GameId = gameId }.Encode());
        }

        int added = 0;
        var questVillagers = new List<WorldQuestVillagerEntry>();
        var changed = nearby.Where(npc => !session.VisibleNpcIds.Contains(npc.GameId)).ToArray();
        var markers = changed.Length == 0 ? null : _hooks.GetNpcQuestMarkers?.Invoke(session, changed);
        foreach (var npc in changed)
        {
            if (!session.VisibleNpcIds.Add(npc.GameId))
                continue;

            short marker = npc.IsCompanion ? (short)0
                : markers?.GetValueOrDefault(new QuestNpc(npc.Template.HuntingZoneId, npc.Template.TemplateId)) ?? 0;
            await send(BuildSpawnNpcPacket(npc, marker));
            added++;
            if (marker != 0)
            {
                await UpdateQuestMarkerAsync(session, npc, marker, send);
                questVillagers.Add(new WorldQuestVillagerEntry
                {
                    Template = npc.Template.TemplateId, HuntingZone = npc.Template.HuntingZoneId,
                    X = npc.X, Y = npc.Y, Z = npc.Z, Zone = space.ZoneId
                });
            }
        }

        if (questVillagers.Count > 0)
            await send(new SWorldQuestVillagerInfoPacket { Npcs = questVillagers }.Encode());
        return added;
    }

    private static Task UpdateQuestMarkerAsync(ClientSession session, SpawnedNpc npc, short marker, Func<byte[], Task> send)
    {
        ulong gameId = npc.GameId;
        if (session.VisibleQuestMarkers.GetValueOrDefault(gameId) == marker)
            return Task.CompletedTask;

        if (marker == 0)
            session.VisibleQuestMarkers.Remove(gameId);
        else
            session.VisibleQuestMarkers[gameId] = marker;

        Console.WriteLine($"[Session {session.SessionId}] Quest marker {marker} for NPC {npc.Template.HuntingZoneId}:{npc.Template.TemplateId}.");
        return send(new SQuestVillagerInfoPacket { GameId = gameId, Marker = marker }.Encode());
    }

    private static byte[] BuildSpawnNpcPacket(SpawnedNpc npc, short marker) => new SSpawnNpcPacket
    {
        GameId = npc.GameId, Level = npc.Template.Level, MaxHp = npc.MaxHp,
        X = npc.X, Y = npc.Y, Z = npc.Z, Heading = npc.Heading,
        TemplateId = (uint)npc.Template.TemplateId, HuntingZoneId = (ushort)npc.Template.HuntingZoneId,
        ShapeId = npc.Template.ShapeId, HpLevel = npc.ComputeHpLevel(), QuestInfo = marker,
        Relation = npc.CanBeAttacked ? 10 : 12, Villager = !npc.CanBeAttacked,
        Aggressive = npc.IsHostile, Target = npc.AggroTargetGameId, RunSpeed = NpcRunSpeed
    }.Encode();
}
