// SPDX-License-Identifier: AGPL-3.0-only

using System.Numerics;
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
    private readonly ICharacterSettingsStore? _settings;
    private readonly PartyManager? _parties;
    private readonly QuestHandlers? _quests;
    private readonly List<Func<ClientSession, SpawnedNpc, CancellationToken, Task>> _onMonsterKilled = [];
    private uint _nextActionId = 1;
    private uint _nextHitId = 1;

    public CombatHandlers(
        WorldManager world,
        WorldHandlers worldHandlers,
        GameDataCatalog catalog,
        ICharacterSettingsStore? settings = null,
        PartyManager? parties = null,
        QuestHandlers? quests = null)
    {
        _world = world;
        _worldHandlers = worldHandlers;
        _catalog = catalog;
        _settings = settings;
        _parties = parties;
        _quests = quests;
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
        if (!HasValidInstanceCastLists(packet, payloadStart: 56))
            return Task.CompletedTask;
        var req = CStartInstanceSkillPacket.Decode(packet);
        return PlayInstanceActionAsync(session, req.SkillId, req.X, req.Y, req.Z, req.Heading, req.Targets, req.Endpoints, ct);
    }

    [PacketHandler(GameOpcode.C_START_INSTANCE_SKILL_EX)]
    public Task OnStartInstanceSkillEx(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CStartInstanceSkillExPacket.Decode(packet);
        return PlaySkillActionAsync(session, req.SkillId, req.X, req.Y, req.Z, req.Heading, moving: false, req.DestX, req.DestY, req.DestZ, target: 0, ct);
    }

    [PacketHandler(GameOpcode.C_START_COMBO_INSTANT_SKILL)]
    public Task OnStartComboInstantSkill(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (!HasValidInstanceCastLists(packet, payloadStart: 42))
            return Task.CompletedTask;
        var req = CStartComboInstantSkillPacket.Decode(packet);
        return PlayInstanceActionAsync(session, req.SkillId, req.X, req.Y, req.Z, req.Heading, req.Targets, req.Endpoints, ct);
    }

    private static bool HasValidInstanceCastLists(byte[] packet, int payloadStart)
    {
        var reader = new PacketReader(packet);
        return reader.HasValidLinkedArray(headerOffset: 12, payloadStart, elementSize: 20)
            && reader.HasValidLinkedArray(headerOffset: 16, payloadStart, elementSize: 16);
    }

    private Task PlayInstanceActionAsync(ClientSession session, ulong skillId, float x, float y, float z, short heading,
        IReadOnlyList<InstanceSkillTarget> targets, IReadOnlyList<SkillEndpoint> endpoints, CancellationToken ct)
    {
        var aim = endpoints.FirstOrDefault(point => ClientSession.IsWorldPosition(point.X, point.Y, point.Z)
            && (point.X != 0 || point.Y != 0 || point.Z != 0));
        ulong target = targets.FirstOrDefault(entry => entry.GameId != 0 && entry.GameId != session.GameId)?.GameId ?? 0;
        return PlaySkillActionAsync(session, skillId, x, y, z, heading, moving: false, aim?.X ?? x, aim?.Y ?? y, aim?.Z ?? z, target, ct);
    }

    [PacketHandler(GameOpcode.C_START_TARGETED_SKILL)]
    public Task OnStartTargetedSkill(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CStartTargetedSkillPacket.Decode(packet);
        ulong target = req.Targets.FirstOrDefault()?.GameId ?? 0;
        return PlaySkillActionAsync(session, req.SkillId, req.X, req.Y, req.Z, req.Heading, moving: false, req.DestX, req.DestY, req.DestZ, target, ct);
    }

    [PacketHandler(GameOpcode.C_PRESS_SKILL)]
    public Task OnPressSkill(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (packet.Length < 35)
            return Task.CompletedTask;

        var req = CPressSkillPacket.Decode(packet);
        if (!req.Press)
            return ReleasePressSkillAsync(session, req.SkillId, req.X, req.Y, req.Z, req.Heading, ct);

        return PlaySkillActionAsync(session, req.SkillId, req.X, req.Y, req.Z, req.Heading, moving: false, req.X, req.Y, req.Z, target: 0, ct,
            heldInput: true);
    }

    private async Task ReleasePressSkillAsync(ClientSession session, ulong skillId, float x, float y, float z, short heading, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || !session.Alive || session.ActiveSkill is not { } active
            || session.Player.PressedSkillActionId != active.ActionId
            || (active.SkillId & SkillTemplateMask) != (skillId & SkillTemplateMask))
            return;

        session.Player.PressedSkillActionId = null;
        uint playerSkillId = (uint)(skillId & SkillTemplateMask);
        var cast = _catalog.FindPlayerSkill(session.TemplateId, playerSkillId);
        if (cast is { HitOnRelease: true, IsNonDamaging: false })
        {
            float dx = x - session.X, dy = y - session.Y, dz = z - session.Z;
            if (dx * dx + dy * dy + dz * dz <= 1500f * 1500f)
                session.UpdatePosition(x, y, z, heading);
            var hitTargets = _worldHandlers.FindCombatTargets(session, session.X, session.Y, session.Z, 0, cast, session.Heading);
            if (hitTargets.Count > 0)
                await ResolveSkillHitsAsync(session, active.SkillId, hitTargets, ct);
        }

        if (session.ActiveSkill == active && cast?.HitOnRelease == true)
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
    [PacketHandler(GameOpcode.C_NOTIFY_LOCATION_IN_DASH, quiet: true)]
    public Task OnNotifyLocationInAction(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || !session.Alive || session.ActiveSkill is not { } action
            || packet.Length < 30)
            return Task.CompletedTask;

        // TW-100.02 / standard layout starts at +4 (min 30B); GF 115.02 padded layout starts at +12 (min 38B).
        // Parse from the front so any trailing fields appended in newer builds never shift our offsets.
        uint activeTemplate = (uint)(action.SkillId & SkillTemplateMask);
        int bodyOffset = -1;
        var probe = new PacketReader(packet) { Position = 4 };
        if ((probe.ReadUInt64() & SkillTemplateMask) == activeTemplate)
        {
            bodyOffset = 4;
        }
        else if (packet.Length >= 38)
        {
            probe.Position = 12;
            if ((probe.ReadUInt64() & SkillTemplateMask) == activeTemplate)
                bodyOffset = 12;
        }
        if (bodyOffset < 0)
        {
            Console.WriteLine($"[Session {session.SessionId}] Action location skill mismatch (len={packet.Length}, active=0x{action.SkillId:X}, stage={action.Stage}).");
            return Task.CompletedTask;
        }

        var reader = new PacketReader(packet) { Position = bodyOffset };
        reader.ReadUInt64(); // skillId (already matched)
        uint stage = reader.ReadUInt32();
        if (stage != action.Stage)
            return Task.CompletedTask;
        float x = reader.ReadSingle();
        float y = reader.ReadSingle();
        float z = reader.ReadSingle();
        short heading = reader.ReadInt16();

        if (!(Vector3.DistanceSquared(action.Origin, new(x, y, z)) <= 800f * 800f)
            || !_worldHandlers.TryUpdateActionPosition(session, x, y, z, heading))
            return Task.CompletedTask;

        return _world.BroadcastInZoneAsync(session.Space, new SUserLocationInActionPacket
        {
            GameId = session.GameId, X = x, Y = y, Z = z, Heading = heading
        }.Encode(), excludeGameId: session.GameId, ct);
    }

    private Task CancelActionAsync(ClientSession session, ulong skillId, uint type, CancellationToken ct) =>
        session.ActiveSkill is { } action && action.SkillId == skillId
            ? EndActionAsync(session, action, type, ct)
            : Task.CompletedTask;

    private Task EndActionAsync(ClientSession session, PlayerAction action, uint type, CancellationToken ct)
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
        return _world.BroadcastInZoneAsync(session.Space, end, excludeGameId: null, ct);
    }

    private async Task PlaySkillActionAsync(
        ClientSession session,
        ulong skillId,
        float x, float y, float z,
        short heading,
        bool moving,
        float destX, float destY, float destZ,
        ulong target,
        CancellationToken ct,
        bool heldInput = false)
    {
        if (session.ActiveCharacter is null || !session.Alive)
            return;

        uint playerSkillId = (uint)(skillId & SkillTemplateMask);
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

        var cooldown = _catalog.FindSkillCooldown(session.TemplateId, playerSkillId);
        long now = Environment.TickCount64;
        if (cooldown is { CooldownGroup: > 0 } && session.Player.SharedCooldowns.GetValueOrDefault(cooldown.CooldownGroup) > now)
        {
            await RejectSkillAsync(session, playerSkillId, ct);
            return;
        }
        if (cooldown is { CooldownMs: > 0 } && !await TryStartCooldownAsync(session, playerSkillId, cooldown, ct))
            return;
        if (cooldown is { CooldownGroup: > 0, SharedCooldownMs: > 0 })
            session.Player.SharedCooldowns[cooldown.CooldownGroup] = now + cooldown.SharedCooldownMs;

        if (mpCost > 0)
        {
            session.ConsumeMp(mpCost);
            await session.SendPacketAsync(new SPlayerChangeMpPacket
            {
                Current = session.CurrentMp, Max = session.MaxMp, Diff = -mpCost,
                Target = session.GameId, Source = session.GameId
            }.Encode(), ct);
            await _worldHandlers.BroadcastPartyVitalsAsync(session, hpChanged: false, mpChanged: true, ct);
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

        Console.WriteLine($"[Session {session.SessionId}] Cast skill 0x{skillId:X} (id={playerSkillId}) at ({x:F1}, {y:F1}, {z:F1})");

        if (session.ActiveSkill is { } previous)
            await EndActionAsync(session, previous, 4, ct);

        session.MarkCombatActivity();
        if (!session.InCombatStance)
        {
            session.InCombatStance = true;
            await _world.BroadcastInZoneAsync(session.Space,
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
        session.ActiveSkill = new PlayerAction(actionId, skillId, new(x, y, z));
        session.Player.PressedSkillActionId = heldInput ? actionId : null;
        int invincibleMs = cast?.InvincibleMs ?? 0;
        session.SkillInvincibleUntil = Environment.TickCount64 + invincibleMs;
        session.UpdatePosition(x, y, z, heading);

        int[] stageDurations = cast?.StageDurationsMs is { Length: > 0 } configured
            ? configured
            : [Math.Max(700, invincibleMs)];

        byte[] stage = BuildPlayerActionStage(session, x, y, z, heading, skillId, stage: 0, actionId, moving, destX, destY, destZ, target, cast?.StageAnimSeqs);
        await _world.BroadcastInZoneAsync(session.Space, stage, excludeGameId: null, ct);

        if (cast?.IsNonDamaging != true && !(heldInput && cast?.HitOnRelease == true))
        {
            if (cast?.Projectile is { } projectile)
            {
                if (projectile.LaunchDelayMs > 0)
                    _ = LaunchProjectileAfterDelayAsync(session, session.ZoneVisit, actionId, skillId, projectile, heading, destX, destY, destZ, target, ct);
                else
                    await LaunchProjectileAsync(session, skillId, projectile, x, y, z, heading, destX, destY, destZ, target, ct);
            }
            else
            {
                var impacts = cast?.Impacts is { Length: > 0 } configuredImpacts
                    ? configuredImpacts
                    : [new SkillImpact(cast?.HitDelayMs ?? 0, [])];
                int lastImpact = impacts.Max(impact => impact.DelayMs);
                if (lastImpact >= stageDurations.Sum())
                {
                    stageDurations = (int[])stageDurations.Clone();
                    stageDurations[^1] += lastImpact - stageDurations.Sum() + 80;
                }
                foreach (var impact in impacts)
                {
                    if (impact.DelayMs > 0)
                    {
                        _ = ResolveSkillHitsAfterDelayAsync(session, session.ZoneVisit, actionId, skillId, cast, target, impact, ct);
                    }
                    else
                    {
                        var hitTargets = _worldHandlers.FindCombatTargets(session, x, y, z, target, cast, heading, impact.Areas);
                        if (hitTargets.Count > 0)
                            await ResolveSkillHitsAsync(session, skillId, hitTargets, ct, impact.DamageMultiplier);
                    }
                }
            }
        }

        float effectiveRootMotion = cast?.RootMotionDistance ?? 0f;
        if (cast?.MovesCaster == true && MathF.Abs(effectiveRootMotion) < 10f)
        {
            float evadeDist = cast.AttackRange > 0f ? Math.Clamp(cast.AttackRange, 150f, 300f) : 250f;
            // Sorcerer (70100), Archer (60100), and Priest (260100) Backstep evade backward along -heading.
            bool isBackwardEvade = playerSkillId is 70100 or 60100 or 260100;
            effectiveRootMotion = isBackwardEvade ? -evadeDist : evadeDist;
        }
        _ = AdvanceActionStagesAsync(session, session.ZoneVisit, actionId, skillId, stageDurations, invincibleMs,
            moving, cast?.MovesCaster == true, effectiveRootMotion, cast?.StageAnimSeqs,
            destX, destY, destZ, target, ct);
    }

    private async Task ResolveSkillHitsAfterDelayAsync(
        ClientSession session, int zoneVisit, uint actionId, ulong skillId,
        PlayerSkillInfo? cast, ulong target, SkillImpact impact, CancellationToken ct)
    {
        try
        {
            await Task.Delay(impact.DelayMs, ct);
            await session.RunInWorldAsync(zoneVisit, async () =>
            {
                if (!session.Alive || session.ActiveSkill is not { } active || active.ActionId != actionId)
                    return false;
                var hitTargets = _worldHandlers.FindCombatTargets(session, session.X, session.Y, session.Z, target, cast, session.Heading, impact.Areas);
                if (hitTargets.Count > 0)
                    await ResolveSkillHitsAsync(session, skillId, hitTargets, ct, impact.DamageMultiplier);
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
        float destX, float destY, float destZ, ulong target,
        SkillAnimSeq[][]? stageAnimSeqs = null) =>
        new SActionStagePacket
        {
            AnimSeq = ToWireAnimSeq(stageAnimSeqs, (int)stage),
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

    private static ActionStageAnimSeq[] ToWireAnimSeq(SkillAnimSeq[][]? stages, int stageIndex)
    {
        if (stages is null || stageIndex < 0 || stageIndex >= stages.Length || stages[stageIndex].Length == 0)
            return [];
        // Only send explicit AnimSeq overrides when at least one sequence carries non-zero root-motion distance;
        // sending Distance=0 overrides native Unreal root motion and breaks skills like Evasive Roll.
        if (!stages[stageIndex].Any(s => MathF.Abs(s.Distance) > 0.01f))
            return [];
        return stages[stageIndex].Select(s => new ActionStageAnimSeq
        {
            Duration = s.DurationMs,
            XyRate = s.XyRate,
            ZRate = s.ZRate,
            Distance = s.Distance
        }).ToArray();
    }

    private const uint SkillTemplateMask = 0x0FFFFFFF;
    private static ulong EncodeActionSkillId(uint skillId) => (1UL << 28) | (skillId & SkillTemplateMask);

    private static Task RejectSkillAsync(ClientSession session, uint skillId, CancellationToken ct) =>
        session.SendPacketAsync(new SCannotStartSkillPacket { SkillId = EncodeActionSkillId(skillId) }.Encode(), ct);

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
            SkillId = EncodeActionSkillId(cooldown.SkillId),
            Milliseconds = usesStacks ? cooldown.CooldownMs : remaining,
            UsedStacks = usesStacks ? (uint)recharges.Count : 0,
            NextStackMilliseconds = usesStacks ? remaining : 0
        }.Encode(), ct);
        return true;
    }

    private async Task AdvanceActionStagesAsync(
        ClientSession session, int zoneVisit, uint actionId, ulong skillId,
        int[] stageDurations, int invincibleMs, bool moving, bool movesCaster,
        float rootMotionDistance, SkillAnimSeq[][]? stageAnimSeqs,
        float destX, float destY, float destZ, ulong target, CancellationToken ct)
    {
        try
        {
            for (int i = 0; i < stageDurations.Length; i++)
            {
                bool isLastStage = i == stageDurations.Length - 1;
                int delayMs = isLastStage
                    ? Math.Max(stageDurations[i], invincibleMs)
                    : stageDurations[i];
                await Task.Delay(Math.Clamp(delayMs, 150, 4000), ct);

                // For evade/movement skills (e.g. Sorcerer Backstep), allow a brief grace window if the client's
                // C_NOTIFY_LOCATION_IN_ACTION hasn't arrived yet so S_ACTION_END doesn't snap the player back to origin.
                if (isLastStage && movesCaster && session.ActiveSkill is { } pending && pending.ActionId == actionId
                    && Vector3.DistanceSquared(pending.Origin, new(session.X, session.Y, session.Z)) < 25f)
                {
                    await Task.Delay(120, ct);
                }

                bool stillActive = await session.RunInWorldAsync(zoneVisit, async () =>
                {
                    if (session.ActiveSkill is not { } action || action.ActionId != actionId)
                        return false;

                    if (i + 1 < stageDurations.Length)
                    {
                        session.ActiveSkill = action with { Stage = (uint)(i + 1) };
                        byte[] nextStage = BuildPlayerActionStage(session, session.X, session.Y, session.Z, session.Heading,
                            skillId, stage: (uint)(i + 1), actionId, moving, destX, destY, destZ, target, stageAnimSeqs);
                        await _world.BroadcastInZoneAsync(session.Space, nextStage, excludeGameId: null, ct);
                        return true;
                    }

                    // If this was a movement/dodge skill (e.g. Backstep) and the client didn't send an intermediate
                    // location update before S_ACTION_END, advance to the requested destination or root-motion offset
                    // instead of snapping back to origin.
                    float movedSq = Vector3.DistanceSquared(action.Origin, new(session.X, session.Y, session.Z));
                    if (movesCaster && movedSq < 25f)
                    {
                        float destDistSq = Vector3.DistanceSquared(action.Origin, new(destX, destY, destZ));
                        if (destDistSq is >= 100f and <= 800f * 800f && ClientSession.IsWorldPosition(destX, destY, destZ))
                        {
                            _worldHandlers.TryUpdateActionPosition(session, destX, destY, destZ, session.Heading);
                        }
                        else if (MathF.Abs(rootMotionDistance) is >= 10f and <= 800f)
                        {
                            float rad = session.Heading * (MathF.PI / 32768f);
                            float endX = session.X + MathF.Cos(rad) * rootMotionDistance;
                            float endY = session.Y + MathF.Sin(rad) * rootMotionDistance;
                            _worldHandlers.TryUpdateActionPosition(session, endX, endY, session.Z, session.Heading);
                        }
                    }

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
