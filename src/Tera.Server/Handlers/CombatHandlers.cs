// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed partial class CombatHandlers
{
    private readonly WorldManager _world;
    private readonly WorldHandlers _worldHandlers;
    private readonly GameDataCatalog _catalog;
    private readonly IInventoryStore? _inventoryStore;
    private readonly InventoryHandlers? _inventoryHandlers;
    private readonly List<Func<ClientSession, SpawnedNpc, CancellationToken, Task>> _onMonsterKilled = [];
    private uint _nextActionId = 1;
    private uint _nextHitId = 1;

    public CombatHandlers(
        WorldManager world,
        WorldHandlers worldHandlers,
        GameDataCatalog catalog,
        IInventoryStore? inventoryStore = null,
        InventoryHandlers? inventoryHandlers = null)
    {
        _world = world;
        _worldHandlers = worldHandlers;
        _catalog = catalog;
        _inventoryStore = inventoryStore;
        _inventoryHandlers = inventoryHandlers;
    }

    public void RegisterMonsterKilledHook(Func<ClientSession, SpawnedNpc, CancellationToken, Task> hook) =>
        _onMonsterKilled.Add(hook);

    [PacketHandler(GameOpcode.C_START_SKILL)]
    public Task OnStartSkill(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CStartSkillPacket.Decode(packet);
        return PlaySkillActionAsync(session, req.SkillId, req.X, req.Y, req.Z, req.Heading, req.Moving, req.DestX, req.DestY, req.DestZ, req.Target, ct);
    }

    [PacketHandler(GameOpcode.C_START_INSTANCE_SKILL)]
    public Task OnStartInstanceSkill(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CStartInstanceSkillPacket.Decode(packet);
        return PlaySkillActionAsync(session, req.SkillId, req.X, req.Y, req.Z, req.Heading, moving: false, req.X, req.Y, req.Z, target: 0, ct);
    }

    [PacketHandler(GameOpcode.C_START_INSTANCE_SKILL_EX)]
    public Task OnStartInstanceSkillEx(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CStartInstanceSkillExPacket.Decode(packet);
        return PlaySkillActionAsync(session, req.SkillId, req.X, req.Y, req.Z, req.Heading, moving: false, req.DestX, req.DestY, req.DestZ, target: 0, ct);
    }

    [PacketHandler(GameOpcode.C_HIT_USER_PROJECTILE)]
    public async Task OnHitUserProjectile(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || !session.Alive || packet.Length < 29)
            return;

        var req = CHitUserProjectilePacket.Decode(packet);
        var reader = new PacketReader(packet);
        ushort count = reader.ReadUInt16();
        ushort offset = reader.ReadUInt16();
        var targets = new List<ulong>(Math.Min(count, (ushort)16));
        for (int i = 0; i < count && offset >= 29 && offset + 12 <= packet.Length; i++)
        {
            var entryReader = new PacketReader(packet) { Position = offset };
            _ = entryReader.ReadUInt16(); // here
            ushort next = entryReader.ReadUInt16();
            ulong targetGameId = entryReader.ReadUInt64();
            if (targetGameId != 0)
                targets.Add(targetGameId);
            if (next <= offset)
                break;
            offset = next;
        }

        ulong skillId = session.ActiveSkill?.SkillId ?? 0x10002774UL;
        foreach (ulong targetGameId in targets)
        {
            var hits = _worldHandlers.FindCombatTargets(session, req.X, req.Y, req.Z, targetGameId);
            if (hits.Count > 0)
                await ResolveSkillHitsAsync(session, skillId, hits, ct);
        }

        if (req.End)
        {
            byte[] endPkt = new SEndUserProjectilePacket
            {
                Id = req.Id,
                Unk1 = false,
                Unk2 = true,
                Target = targets.FirstOrDefault()
            }.Encode();
            await _world.BroadcastInZoneAsync(session.CurrentZoneId, endPkt, excludeGameId: null, ct);
        }
    }

    [PacketHandler(GameOpcode.C_START_COMBO_INSTANT_SKILL)]
    public Task OnStartComboInstantSkill(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CStartComboInstantSkillPacket.Decode(packet);
        return PlaySkillActionAsync(session, req.SkillId, req.X, req.Y, req.Z, req.Heading, moving: false, req.X, req.Y, req.Z, target: 0, ct);
    }

    [PacketHandler(GameOpcode.C_START_TARGETED_SKILL)]
    public Task OnStartTargetedSkill(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CStartTargetedSkillPacket.Decode(packet);
        return PlaySkillActionAsync(session, req.SkillId, req.X, req.Y, req.Z, req.Heading, moving: false, req.DestX, req.DestY, req.DestZ, target: 0, ct);
    }

    [PacketHandler(GameOpcode.C_PRESS_SKILL)]
    public Task OnPressSkill(ClientSession session, byte[] packet, CancellationToken ct)
    {
        ulong skillId;
        bool press;
        float x, y, z;
        short heading;

        // GF 115.02 C_PRESS_SKILL.5 carries an 8-byte prefix before skillId (49 bytes total);
        // fallback to legacy 27-byte layout for synthetic tests.
        if (packet.Length >= 41)
        {
            var reader = new PacketReader(packet);
            reader.Position = 12; // 4-byte header + 8-byte prefix
            skillId = reader.ReadUInt64();
            press = reader.ReadBool();
            x = reader.ReadSingle();
            y = reader.ReadSingle();
            z = reader.ReadSingle();
            heading = reader.ReadInt16();
        }
        else
        {
            var req = CPressSkillPacket.Decode(packet);
            skillId = req.SkillId;
            press = req.Press;
            x = req.X;
            y = req.Y;
            z = req.Z;
            heading = req.Heading;
        }

        if (!press)
        {
            // Release of a charge skill (e.g. Arcane Pulse): resolve hits and end cleanly
            return ReleasePressSkillAsync(session, skillId, x, y, z, heading, ct);
        }

        return PlaySkillActionAsync(session, skillId, x, y, z, heading, moving: false, x, y, z, target: 0, ct);
    }

    private async Task ReleasePressSkillAsync(ClientSession session, ulong skillId, float x, float y, float z, short heading, CancellationToken ct)
    {
        if (ClientSession.IsWorldPosition(x, y, z))
            session.UpdatePosition(x, y, z, heading);

        uint playerSkillId = (uint)(skillId & 0x0FFFFFFF);
        var cast = _catalog.FindPlayerSkill(session.TemplateId, playerSkillId);
        if (cast?.IsNonDamaging != true)
        {
            var hitTargets = _worldHandlers.FindCombatTargets(session, session.X, session.Y, session.Z, 0, cast, session.Heading);
            if (hitTargets.Count > 0)
                await ResolveSkillHitsAsync(session, skillId, hitTargets, ct);
        }

        if (session.ActiveSkill is { } active)
            await EndActionAsync(session, active, 0, ct);
    }

    [PacketHandler(GameOpcode.C_NOTIMELINE_SKILL)]
    public Task OnNoTimelineSkill(ClientSession session, byte[] packet, CancellationToken ct)
    {
        ulong skillId;
        if (packet.Length >= 20)
        {
            var reader = new PacketReader(packet);
            reader.Position = 12; // 4-byte header + 8-byte prefix
            skillId = reader.ReadUInt64();
        }
        else
        {
            skillId = CNotimelineSkillPacket.Decode(packet).SkillId;
        }
        return PlaySkillActionAsync(session, skillId, session.X, session.Y, session.Z, session.Heading, moving: false, session.X, session.Y, session.Z, target: 0, ct);
    }

    [PacketHandler(GameOpcode.C_CANCEL_SKILL)]
    public Task OnCancelSkill(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (packet.Length != 24)
            return Task.CompletedTask;
        var req = CCancelSkillPacket.Decode(packet);
        return CancelActionAsync(session, req.SkillId, req.Type, ct);
    }

    [PacketHandler(GameOpcode.C_NOTIFY_LOCATION_IN_ACTION, quiet: true)]
    public Task OnNotifyLocationInAction(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || !session.Alive || packet.Length < 30)
            return Task.CompletedTask;

        float x, y, z;
        short heading;
        // GF 115.02 C_NOTIFY_LOCATION_IN_ACTION carries an 8-byte prefix before skillId (38 bytes total)
        if (packet.Length >= 38)
        {
            var reader = new PacketReader(packet);
            reader.Position = 24; // 4 header + 8 prefix + 8 skillId + 4 stage
            x = reader.ReadSingle();
            y = reader.ReadSingle();
            z = reader.ReadSingle();
            heading = reader.ReadInt16();
        }
        else
        {
            var req = CNotifyLocationInActionPacket.Decode(packet);
            x = req.X;
            y = req.Y;
            z = req.Z;
            heading = req.Heading;
        }

        if (ClientSession.IsWorldPosition(x, y, z))
            session.UpdatePosition(x, y, z, heading);
        return Task.CompletedTask;
    }

    private Task CancelActionAsync(ClientSession session, ulong skillId, uint type, CancellationToken ct) =>
        session.ActiveSkill is { } action && action.SkillId == skillId
            ? EndActionAsync(session, action, type, ct)
            : Task.CompletedTask;

    private Task EndActionAsync(ClientSession session, (uint ActionId, ulong SkillId) action, uint type, CancellationToken ct)
    {
        session.ActiveSkill = null;
        session.SkillInvincibleUntil = 0;
        byte[] end = new SActionEndPacket
        {
            GameId = session.GameId,
            X = session.X,
            Y = session.Y,
            Z = session.Z,
            Heading = session.Heading,
            TemplateId = session.TemplateId,
            SkillId = action.SkillId,
            Type = type,
            ActionId = action.ActionId
        }.Encode();
        return _world.BroadcastInZoneAsync(session.CurrentZoneId, end, excludeGameId: null, ct);
    }

    private async Task PlaySkillActionAsync(
        ClientSession session,
        ulong skillId,
        float x, float y, float z,
        short heading,
        bool moving,
        float destX, float destY, float destZ,
        ulong target,
        CancellationToken ct)
    {
        if (session.ActiveCharacter is null || !session.Alive)
            return;

        uint playerSkillId = (uint)(skillId & 0x0FFFFFFF);
        uint mountVehicleId = _catalog.FindMountVehicleBySkillId(playerSkillId);
        if (mountVehicleId > 0)
        {
            uint nextMount = session.MountId == mountVehicleId ? 0u : mountVehicleId;
            await _worldHandlers.MountAsync(session, nextMount, ct);
            return;
        }

        if (session.MountId != 0)
            await _worldHandlers.MountAsync(session, 0, ct);

        var cast = _catalog.FindPlayerSkill(session.TemplateId, playerSkillId);
        int mpCost = cast?.MpCost ?? 0;
        if (mpCost > session.CurrentMp)
        {
            await RejectSkillAsync(session, playerSkillId, ct);
            return;
        }

        if (_catalog.FindSkillCooldown(session.TemplateId, playerSkillId) is { CooldownMs: > 0 } cooldown
            && !await TryStartCooldownAsync(session, playerSkillId, cooldown, ct))
            return;

        if (mpCost > 0)
        {
            session.ConsumeMp(mpCost);
            await session.SendPacketAsync(new SPlayerChangeMpPacket
            {
                Current = session.CurrentMp, Max = session.MaxMp, Diff = -mpCost,
                Target = session.GameId, Source = session.GameId
            }.Encode(), ct);
        }

        // Guard against any malformed/out-of-range coordinates so skills never teleport the player
        float dx = x - session.X;
        float dy = y - session.Y;
        float dz = z - session.Z;
        bool coordsValid = ClientSession.IsWorldPosition(x, y, z)
            && !(MathF.Abs(x) < 1f && MathF.Abs(y) < 1f)
            && dx * dx + dy * dy + dz * dz <= 1500f * 1500f;
        if (!ClientSession.IsWorldPosition(destX, destY, destZ))
            coordsValid = false;

        if (!coordsValid)
        {
            x = session.X;
            y = session.Y;
            z = session.Z;
            heading = session.Heading;
            destX = x;
            destY = y;
            destZ = z;
        }

        Console.WriteLine($"[Session {session.SessionId}] Cast skill 0x{skillId:X} (id={skillId & 0xFFFFFF}) at ({x:F1}, {y:F1}, {z:F1})");

        if (session.ActiveSkill is { } previous)
            await EndActionAsync(session, previous, 4, ct);

        session.MarkCombatActivity();
        if (!session.InCombatStance)
        {
            session.InCombatStance = true;
            await _world.BroadcastInZoneAsync(session.CurrentZoneId,
                new SUserStatusPacket { GameId = session.GameId, Status = 1, BySkill = true }.Encode(), excludeGameId: null, ct);
        }

        if (session.Player.CurrentStamina < PlayerState.MaxStamina)
        {
            session.Player.CurrentStamina = Math.Min(PlayerState.MaxStamina, session.Player.CurrentStamina + 75);
            await session.SendPacketAsync(new SPlayerChangeStaminaPacket
            {
                Current = session.Player.CurrentStamina,
                Max = PlayerState.MaxStamina
            }.Encode(), ct, quiet: true);
        }

        uint actionId = Interlocked.Increment(ref _nextActionId);
        session.ActiveSkill = (actionId, skillId);
        int invincibleMs = cast?.InvincibleMs ?? 0;
        session.SkillInvincibleUntil = Environment.TickCount64 + invincibleMs;
        session.UpdatePosition(x, y, z, heading);

        int[] stageDurations = cast?.StageDurationsMs is { Length: > 0 } configured
            ? configured
            : [Math.Max(700, invincibleMs)];

        byte[] stage = BuildPlayerActionStage(session, x, y, z, heading, skillId, stage: 0, actionId, moving, destX, destY, destZ, target);
        await _world.BroadcastInZoneAsync(session.CurrentZoneId, stage, excludeGameId: null, ct);

        if (cast?.IsNonDamaging != true)
        {
            int hitDelayMs = cast?.HitDelayMs ?? 0;
            if (hitDelayMs > 0)
            {
                _ = ResolveSkillHitsAfterDelayAsync(session, session.ZoneVisit, actionId, skillId, cast, target, hitDelayMs, ct);
            }
            else
            {
                var hitTargets = _worldHandlers.FindCombatTargets(session, x, y, z, target, cast, heading);
                if (hitTargets.Count > 0)
                    await ResolveSkillHitsAsync(session, skillId, hitTargets, ct);
            }
        }

        _ = AdvanceActionStagesAsync(session, session.ZoneVisit, actionId, skillId, stageDurations, invincibleMs, moving, x, y, z, destX, destY, destZ, target, ct);
    }

    private async Task ResolveSkillHitsAfterDelayAsync(
        ClientSession session, int zoneVisit, uint actionId, ulong skillId,
        PlayerSkillInfo? cast, ulong target, int delayMs, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delayMs, ct);
            await session.RunInWorldAsync(zoneVisit, async () =>
            {
                if (!session.Alive || session.ActiveSkill is not { } active || active.ActionId != actionId)
                    return false;
                var hitTargets = _worldHandlers.FindCombatTargets(session, session.X, session.Y, session.Z, target, cast, session.Heading);
                if (hitTargets.Count > 0)
                    await ResolveSkillHitsAsync(session, skillId, hitTargets, ct);
                return true;
            }, false, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Combat] Delayed hit for action {actionId} failed: {ex.Message}");
        }
    }

    private static byte[] BuildPlayerActionStage(
        ClientSession session, float x, float y, float z, short heading,
        ulong skillId, uint stage, uint actionId, bool moving,
        float destX, float destY, float destZ, ulong target) =>
        new SActionStagePacket
        {
            GameId = session.GameId,
            X = x,
            Y = y,
            Z = z,
            Heading = heading,
            TemplateId = session.TemplateId,
            SkillId = skillId,
            Stage = stage,
            Speed = 1.0f,
            ProjectileSpeed = 1.0f,
            ActionId = actionId,
            EffectScale = 1.0f,
            Moving = moving,
            DestX = destX,
            DestY = destY,
            DestZ = destZ,
            Target = target
        }.Encode();

    private static Task RejectSkillAsync(ClientSession session, uint skillId, CancellationToken ct) =>
        session.SendPacketAsync(new SCannotStartSkillPacket { SkillId = skillId }.Encode(), ct);

    private static async Task<bool> TryStartCooldownAsync(ClientSession session, uint castSkillId, PlayerSkillInfo cooldown, CancellationToken ct)
    {
        if (!session.SkillCooldowns.TryGetValue(cooldown.SkillId, out var recharges))
        {
            recharges = new Queue<long>();
            session.SkillCooldowns.Add(cooldown.SkillId, recharges);
        }

        long now = Environment.TickCount64;
        while (recharges.TryPeek(out long ready) && ready <= now)
            recharges.Dequeue();

        int maxStacks = Math.Max(1, cooldown.MaxStacks);
        if (recharges.Count >= maxStacks)
        {
            await RejectSkillAsync(session, castSkillId, ct);
            return false;
        }

        long start = recharges.Count == 0 ? now : recharges.Last();
        recharges.Enqueue(start + cooldown.CooldownMs);

        int remaining = (int)(recharges.Peek() - now);
        bool usesStacks = maxStacks > 1;
        await session.SendPacketAsync(new SStartCooltimeSkillPacket
        {
            SkillId = cooldown.SkillId,
            Milliseconds = usesStacks ? cooldown.CooldownMs : remaining,
            UsedStacks = usesStacks ? (uint)recharges.Count : 0,
            NextStackMilliseconds = usesStacks ? remaining : 0
        }.Encode(), ct);
        return true;
    }

    private async Task AdvanceActionStagesAsync(
        ClientSession session, int zoneVisit, uint actionId, ulong skillId,
        int[] stageDurations, int invincibleMs, bool moving,
        float startX, float startY, float startZ,
        float destX, float destY, float destZ, ulong target, CancellationToken ct)
    {
        try
        {
            for (int i = 0; i < stageDurations.Length; i++)
            {
                int delayMs = i == stageDurations.Length - 1
                    ? Math.Max(stageDurations[i], invincibleMs)
                    : stageDurations[i];
                await Task.Delay(Math.Clamp(delayMs, 150, 4000), ct);

                bool stillActive = await session.RunInWorldAsync(zoneVisit, async () =>
                {
                    if (session.ActiveSkill is not { } action || action.ActionId != actionId)
                        return false;

                    if (i + 1 < stageDurations.Length)
                    {
                        byte[] nextStage = BuildPlayerActionStage(session, session.X, session.Y, session.Z, session.Heading,
                            skillId, stage: (uint)(i + 1), actionId, moving, destX, destY, destZ, target);
                        await _world.BroadcastInZoneAsync(session.CurrentZoneId, nextStage, excludeGameId: null, ct);
                        return true;
                    }

                    // If this was a movement/dodge skill (e.g. Backstep) and the client didn't send an intermediate
                    // location update before S_ACTION_END, advance to the requested destination instead of snapping back
                    float movedSq = (session.X - startX) * (session.X - startX) + (session.Y - startY) * (session.Y - startY);
                    float destDistSq = (destX - startX) * (destX - startX) + (destY - startY) * (destY - startY);
                    if (movedSq < 25f && destDistSq is >= 100f and <= 800f * 800f && ClientSession.IsWorldPosition(destX, destY, destZ))
                        session.UpdatePosition(destX, destY, destZ, session.Heading);

                    await EndActionAsync(session, action, 0, ct);
                    return false;
                }, false, ct);

                if (!stillActive)
                    return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Combat] Action {actionId} failed to advance: {ex.Message}");
        }
    }
}
