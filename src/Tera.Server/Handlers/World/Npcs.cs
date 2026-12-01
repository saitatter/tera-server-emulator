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
    private readonly HashSet<SpawnedNpc> _alertNpcs = [];

    internal async Task RemoveInstanceAsync(WorldSpace space)
    {
        if (!space.IsPrivate)
            return;
        await _npcUpdates.WaitAsync();
        try
        {
            _activeNpcs.RemoveWhere(npc => npc.Space == space);
            _alertNpcs.RemoveWhere(npc => npc.Space == space);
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
            ulong previousTarget = npc.AggroTargetGameId;
            var (hp, killed, _) = npc.ApplyDamage(damage, caster.GameId);
            if (killed || npc.IsHostile)
                _activeNpcs.Add(npc);
            var hit = new NpcHit(hp, previousHp - hp, killed);
            if (killed)
                npc.RespawnAtMs = Environment.TickCount64 + Math.Max(0,
                    npc.Behavior?.RespawnMs ?? (npc.IsAmbientCritter ? 10_000 : caster.Config.NpcRespawnDelayMs));
            await SendNpcHealthAsync(caster, npc, hit.RemainingHp, ct);
            await SendToNpcViewersAsync(npc, buildPackets(hit), ct, despawn: killed);
            await SyncNpcAggroTargetAsync(npc, previousTarget, ct);
            return hit;
        }
        finally
        {
            _npcUpdates.Release();
        }
    }

    private async Task SyncNpcAggroTargetAsync(SpawnedNpc npc, ulong previousTarget, CancellationToken ct)
    {
        ulong target = npc.AggroTargetGameId;
        if (previousTarget == target)
            return;
        if (_world.FindPresence(previousTarget) is { } previous && previous.Space == npc.Space)
            await _world.SendToPresenceAsync(previous, new SNpcTargetUserPacket { Target = npc.GameId, Status = 0 }.Encode(), ct);
        if (_world.FindPresence(target) is { } current && current.Space == npc.Space)
            await _world.SendToPresenceAsync(current, new SNpcTargetUserPacket { Target = npc.GameId, Status = 1 }.Encode(), ct);
    }

}
