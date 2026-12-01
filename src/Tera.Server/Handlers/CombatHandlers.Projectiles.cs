// SPDX-License-Identifier: AGPL-3.0-only

using System.Numerics;
using Tera.DataCenter;
using Tera.Protocol.Generated;

namespace Tera.Server.Handlers;

public sealed partial class CombatHandlers
{
    private long _nextProjectileId;

    private async Task LaunchProjectileAfterDelayAsync(ClientSession session, int visit, uint actionId, ulong skillId,
        ProjectileSpec projectile, short heading, float destX, float destY, float destZ, ulong target, CancellationToken ct)
    {
        try
        {
            await Task.Delay(Math.Clamp(projectile.LaunchDelayMs, 1, 4000), ct);
            await session.RunInWorldAsync(visit, async () =>
            {
                if (!session.Alive || session.ActiveSkill?.ActionId != actionId)
                    return false;
                await LaunchProjectileAsync(session, skillId, projectile, session.X, session.Y, session.Z,
                    heading, destX, destY, destZ, target, ct);
                return true;
            }, false, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Combat] Projectile launch for action {actionId} failed: {ex.Message}");
        }
    }

    private async Task LaunchProjectileAsync(ClientSession session, ulong skillId, ProjectileSpec projectile,
        float x, float y, float z, short heading, float destX, float destY, float destZ, ulong target, CancellationToken ct)
    {
        if (projectile.Speed is not (>= 20f and <= 100_000f) || projectile.Range is not (> 0f and <= 10_000f)
            || projectile.Radius is not (> 0f and <= 500f))
            return;
        int duration = Math.Max(1, (int)(projectile.Range * 1000f / projectile.Speed));
        if (duration > 30_000)
            return;

        var origin = new Vector3(x, y, z);
        var aim = new Vector3(destX, destY, destZ);
        var direction = aim.LengthSquared() < 0.01f ? Vector3.Zero : aim - origin;
        if (direction.LengthSquared() < 0.01f && target != 0
            && _worldHandlers.GetProjectileAimTarget(session, target, projectile.Range) is { } npc)
            direction = new Vector3(npc.X, npc.Y, npc.Z) - origin;
        if (direction.LengthSquared() < 0.01f)
        {
            float angle = heading * MathF.PI / 32768f;
            direction = new Vector3(MathF.Cos(angle), MathF.Sin(angle), 0);
        }
        var destination = origin + Vector3.Normalize(direction) * projectile.Range;
        if (!ClientSession.IsWorldPosition(destination.X, destination.Y, destination.Z))
            return;

        ulong id = (ulong)Interlocked.Increment(ref _nextProjectileId);
        int visit = session.ZoneVisit;
        WorldSpace space = session.Space;
        await _world.BroadcastInZoneAsync(space, new SStartUserProjectilePacket
        {
            GameId = session.GameId, TemplateId = (int)session.TemplateId, Id = id,
            SkillId = projectile.VisualSkillId == 0 ? skillId & SkillTemplateMask : projectile.VisualSkillId & SkillTemplateMask,
            X = x, Y = y, Z = z, DestX = destination.X, DestY = destination.Y, DestZ = destination.Z,
            Speed = projectile.Speed, Distance = projectile.Range
        }.Encode(), excludeGameId: null, ct);

        _ = ResolveProjectileAsync(session, visit, space, id, skillId, origin, destination, projectile.Radius, duration, ct);
    }

    private async Task ResolveProjectileAsync(ClientSession session, int visit, WorldSpace space, ulong id, ulong skillId,
        Vector3 origin, Vector3 destination, float radius, int duration, CancellationToken ct)
    {
        try
        {
            await Task.Delay(duration, ct);
            ulong target = await session.RunInWorldAsync(visit, async () =>
            {
                var hit = session.Alive ? _worldHandlers.FindProjectileTarget(session, origin, destination, radius) : null;
                if (hit is null)
                    return 0UL;
                await ResolveSkillHitsAsync(session, skillId, [hit], ct);
                return hit.GameId;
            }, 0UL, ct);
            await _world.BroadcastInZoneAsync(space,
                new SEndUserProjectilePacket { Id = id, Target = target }.Encode(), excludeGameId: null, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Combat] Projectile {id} failed to resolve: {ex.Message}");
        }
    }
}
