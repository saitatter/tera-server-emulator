// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Numerics;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed partial class CombatHandlers
{
    private sealed record ActiveProjectile(ulong Id, ClientSession Owner, int ZoneVisit, WorldSpace Space, ulong SkillId,
        Vector3 Origin, Vector3 Destination, float Radius, float Speed, long LaunchedAt);

    private long _nextProjectileId;
    private readonly ConcurrentDictionary<ulong, ActiveProjectile> _projectiles = new();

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
        var launch = new ActiveProjectile(id, session, session.ZoneVisit, session.Space, skillId,
            origin, destination, projectile.Radius, projectile.Speed, Environment.TickCount64);
        _projectiles[id] = launch;
        _ = ResolveProjectileAsync(launch, duration, ct);
        await _world.BroadcastInZoneAsync(launch.Space, new SStartUserProjectilePacket
        {
            GameId = session.GameId, TemplateId = (int)session.TemplateId, Id = id,
            SkillId = projectile.VisualSkillId == 0 ? skillId & SkillTemplateMask : projectile.VisualSkillId & SkillTemplateMask,
            X = x, Y = y, Z = z, DestX = destination.X, DestY = destination.Y, DestZ = destination.Z,
            Speed = projectile.Speed, Distance = projectile.Range
        }.Encode(), excludeGameId: null, ct);

    }

    [PacketHandler(GameOpcode.C_HIT_USER_PROJECTILE, quiet: true)]
    public Task OnProjectileHitReport(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var reader = new PacketReader(packet);
        if (!reader.HasValidLinkedArray(headerOffset: 12, payloadStart: 37, elementSize: 16))
            return Task.CompletedTask;

        var report = CHitUserProjectilePacket.Decode(packet);
        if (!session.Alive || !_projectiles.TryGetValue(report.Id, out var launch)
            || launch.Owner != session || launch.ZoneVisit != session.ZoneVisit || report.Targets.Count == 0
            || !ClientSession.IsWorldPosition(report.X, report.Y, report.Z))
            return Task.CompletedTask;

        var hit = _worldHandlers.FindProjectileTarget(session, launch.Origin, launch.Destination, launch.Radius);
        if (hit is null || !report.Targets.Any(target => target.GameId == hit.GameId))
            return Task.CompletedTask;

        // Confirm that the projectile could already have reached the server-selected target.
        var position = new Vector3(hit.X, hit.Y, hit.Z);
        float distanceAlongPath = Vector3.Dot(position - launch.Origin, Vector3.Normalize(launch.Destination - launch.Origin));
        float traveled = launch.Speed * (Environment.TickCount64 - launch.LaunchedAt + 50) / 1000f;
        return distanceAlongPath <= traveled + launch.Radius
            ? FinishProjectileAsync(launch, hit, ct)
            : Task.CompletedTask;
    }

    private async Task ResolveProjectileAsync(ActiveProjectile launch, int duration, CancellationToken ct)
    {
        try
        {
            await Task.Delay(duration, ct);
            await launch.Owner.RunInWorldAsync(launch.ZoneVisit, async () =>
            {
                var hit = launch.Owner.Alive
                    ? _worldHandlers.FindProjectileTarget(launch.Owner, launch.Origin, launch.Destination, launch.Radius) : null;
                await FinishProjectileAsync(launch, hit, ct);
                return true;
            }, false, ct);
            await FinishProjectileAsync(launch, null, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Combat] Projectile {launch.Id} failed to resolve: {ex.Message}");
        }
        finally
        {
            _projectiles.TryRemove(launch.Id, out _);
        }
    }

    private async Task FinishProjectileAsync(ActiveProjectile launch, SpawnedNpc? hit, CancellationToken ct)
    {
        if (!_projectiles.TryRemove(launch.Id, out _))
            return;

        ulong target = hit is not null && await ResolveSkillHitsAsync(launch.Owner, launch.SkillId, [hit], ct, projectileId: launch.Id)
            ? hit.GameId : 0;
        await _world.BroadcastInZoneAsync(launch.Space,
            new SEndUserProjectilePacket { Id = launch.Id, Target = target }.Encode(), excludeGameId: null, ct);
    }
}
