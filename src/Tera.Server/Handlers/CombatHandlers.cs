// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed class CombatHandlers
{
    private readonly WorldManager _world;
    private readonly WorldHandlers _worldHandlers;
    private readonly GameDataCatalog _catalog;
    private readonly List<Func<ClientSession, SpawnedNpc, CancellationToken, Task>> _onMonsterKilled = [];
    private readonly ConcurrentDictionary<int, HashSet<int>> _activeCrests = new();
    private uint _nextActionId = 1;
    private uint _nextHitId = 1;

    public CombatHandlers(WorldManager world, WorldHandlers worldHandlers, GameDataCatalog catalog)
    {
        _world = world;
        _worldHandlers = worldHandlers;
        _catalog = catalog;
    }

    public void RegisterMonsterKilledHook(Func<ClientSession, SpawnedNpc, CancellationToken, Task> hook) =>
        _onMonsterKilled.Add(hook);

    [PacketHandler(GameOpcode.C_SKILL_LEARN_LIST)]
    public Task OnSkillLearnList(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return session.SendPacketAsync(new SSkillLearnListPacket().Encode(), ct);

        var entries = _catalog.GetSkillsForClass(character.Class, 70, session.TemplateId)
            .Select(s => new SkillLearnEntry
            {
                Id = s.SkillId,
                Active = s.IsActive,
                Cost = (uint)(s.RequiredLevel * 100),
                RequiredLevel = (uint)s.RequiredLevel
            }).ToArray();
        return session.SendPacketAsync(new SSkillLearnListPacket { Skills = entries }.Encode(), ct);
    }

    [PacketHandler(GameOpcode.C_SKILL_LEARN_REQUEST)]
    public async Task OnSkillLearnRequest(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || packet.Length < 13)
            return;

        var req = CSkillLearnRequestPacket.Decode(packet);
        if (req.Id == 0)
            return;

        await _worldHandlers.LearnSkillAsync(session, req.Id, ct);
        await session.SendPacketAsync(new SSkillLearnResultPacket
        {
            Success = true,
            Forced = false,
            OldSkill = 0,
            NewSkill = req.Id
        }.Encode(), ct);
    }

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

    [PacketHandler(GameOpcode.C_CREST_APPLY)]
    public Task OnCrestApply(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return Task.CompletedTask;

        var req = CCrestApplyPacket.Decode(packet);
        var set = _activeCrests.GetOrAdd(character.Id, _ => []);
        lock (set)
        {
            if (req.Enable) set.Add(req.Id);
            else set.Remove(req.Id);
        }
        return session.SendPacketAsync(new SCrestApplyPacket { Id = req.Id, Enable = req.Enable }.Encode(), ct);
    }

    [PacketHandler(GameOpcode.C_CREST_APPLY_LIST)]
    public Task OnCrestApplyList(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return Task.CompletedTask;

        var set = _activeCrests.GetOrAdd(character.Id, _ => []);
        int[] active;
        lock (set)
            active = set.ToArray();
        return SendCrestInfoAsync(session, active, ct);
    }

    [PacketHandler(GameOpcode.C_CREST_DISAPPLY_ALL)]
    public Task OnCrestDisapplyAll(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return Task.CompletedTask;

        var set = _activeCrests.GetOrAdd(character.Id, _ => []);
        lock (set)
            set.Clear();
        return SendCrestInfoAsync(session, [], ct);
    }

    private static Task SendCrestInfoAsync(ClientSession session, int[] activeIds, CancellationToken ct) =>
        session.SendPacketAsync(new SCrestInfoPacket
        {
            Points = 55,
            PointsActive = activeIds.Length * 3,
            Crests = activeIds.Select(id => new CrestEntry { Id = id, Enable = true }).ToArray()
        }.Encode(), ct);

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
        var req = CPressSkillPacket.Decode(packet);
        if (!req.Press)
            return CancelActionAsync(session, req.SkillId, 10, ct);

        return PlaySkillActionAsync(session, req.SkillId, req.X, req.Y, req.Z, req.Heading, moving: false, req.X, req.Y, req.Z, target: 0, ct);
    }

    [PacketHandler(GameOpcode.C_NOTIMELINE_SKILL)]
    public Task OnNoTimelineSkill(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CNotimelineSkillPacket.Decode(packet);
        return PlaySkillActionAsync(session, req.SkillId, session.X, session.Y, session.Z, session.Heading, moving: false, session.X, session.Y, session.Z, target: 0, ct);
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

        var req = CNotifyLocationInActionPacket.Decode(packet);
        if (ClientSession.IsWorldPosition(req.X, req.Y, req.Z))
            session.UpdatePosition(req.X, req.Y, req.Z, req.Heading);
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

        _ = AdvanceActionStagesAsync(session, session.ZoneVisit, actionId, skillId, stageDurations, invincibleMs, moving, destX, destY, destZ, target, ct);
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

    private async Task ResolveSkillHitsAsync(
        ClientSession session,
        ulong skillId,
        IReadOnlyList<SpawnedNpc> targets,
        CancellationToken ct)
    {
        foreach (var npc in targets)
        {
            bool isCrit = Random.Shared.Next(100) < 25;
            long baseDamage = 150L + session.Level * 85L + session.BonusAttack + Random.Shared.Next(0, 80 + session.Level * 15);
            long damage = isCrit ? baseDamage * 2 : baseDamage;

            var hit = await _worldHandlers.HitNpcAsync(session, npc, damage,
                result => BuildNpcHitPackets(session, npc, result, skillId, isCrit), ct);
            if (hit is { Killed: true })
                await HandleMonsterDeathAsync(session, npc, ct);
        }
    }

    private IReadOnlyList<byte[]> BuildNpcHitPackets(ClientSession session, SpawnedNpc npc, WorldHandlers.NpcHit hit, ulong skillId, bool crit)
    {
        var packets = new List<byte[]>
        {
            new SEachSkillResultPacket
            {
                Source = session.GameId, Owner = session.GameId, Target = npc.GameId,
                TemplateId = session.TemplateId, SkillId = skillId, Id = Interlocked.Increment(ref _nextHitId),
                Value = hit.AppliedDamage, Type = 1, DamageType = 1, Crit = crit
            }.Encode(),
            new SCreatureChangeHpPacket
            {
                CurHp = hit.RemainingHp, MaxHp = npc.MaxHp, Diff = -hit.AppliedDamage,
                Target = npc.GameId, Source = session.GameId, Crit = crit
            }.Encode(),
            new SNpcStatusPacket
            {
                GameId = npc.GameId, HpLevel = npc.ComputeHpLevel(),
                Target = hit.Killed ? 0UL : session.GameId, Status = hit.Killed ? 0 : 1
            }.Encode()
        };
        if (npc.IsBoss)
            packets.Add(new SBossGageInfoPacket
            {
                GameId = npc.GameId, HuntingZoneId = (uint)npc.Template.HuntingZoneId,
                TemplateId = (uint)npc.Template.TemplateId, Target = hit.Killed ? 0UL : session.GameId,
                HpDiff = -hit.AppliedDamage, CurHp = hit.RemainingHp, MaxHp = npc.MaxHp
            }.Encode());

        if (hit.Killed)
            packets.Add(new SDespawnNpcPacket { GameId = npc.GameId, X = npc.X, Y = npc.Y, Z = npc.Z, Type = 5 }.Encode());
        return packets;
    }

    private async Task HandleMonsterDeathAsync(ClientSession session, SpawnedNpc npc, CancellationToken ct)
    {
        Console.WriteLine($"[Session {session.SessionId}] Killed '{npc.Template.Name}' (hz={npc.Template.HuntingZoneId}, tid={npc.Template.TemplateId}, lv={npc.Template.Level})");

        long baseXp = npc.Template.Exp > 0 ? npc.Template.Exp : Math.Max(20L, npc.Template.Level * 35L);
        int levelDiff = session.Level - npc.Template.Level;
        double scale = levelDiff switch
        {
            >= 5 => 0.20,
            >= 3 => 0.50,
            >= 1 => 0.80,
            _ => 1.0
        };
        long xpGain = Math.Max(5L, (long)Math.Round(baseXp * scale));
        bool leveledUp = session.AddExp(xpGain, out _);

        await session.SendPacketAsync(new SPlayerChangeExpPacket
        {
            TotalExp = session.Exp,
            GainedTotalExp = xpGain,
            LevelExp = session.Exp,
            NextLevelExp = ClientSession.ExpRequiredForLevel(session.Level)
        }.Encode(), ct);

        if (leveledUp)
        {
            await _world.BroadcastInZoneAsync(session.CurrentZoneId,
                new SUserLevelupPacket { GameId = session.GameId, Level = session.Level }.Encode(),
                excludeGameId: null, ct);
            await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
            await session.SendSystemChatAsync($"Level Up! You are now level {session.Level}.", ct);
        }

        // Notify loot drop & quest progression hooks
        foreach (var hook in _onMonsterKilled)
        {
            try
            {
                await hook(session, npc, ct);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Combat] Post-kill hook error: {ex.Message}");
            }
        }
    }

    internal async Task HandleMonsterRetaliationAsync(ClientSession session, SpawnedNpc npc, CancellationToken ct)
    {
        if (!session.Alive || !npc.Alive)
            return;

        short heading = (short)(MathF.Atan2(session.Y - npc.Y, session.X - npc.X) * (32768f / MathF.PI));
        var skills = _catalog.GetNpcAttackSkills(npc.Template.HuntingZoneId, npc.Template.TemplateId);
        var chosen = skills.Count > 0
            ? skills[Random.Shared.Next(skills.Count)]
            : new NpcAttackSkillInfo(1101, DurationMs: 1400, HitDelayMs: 0, AttackRange: 180f);
        ulong npcSkillId = EncodeNpcActionSkillId(npc.Template.HuntingZoneId, chosen.SkillId);
        uint npcActionId = Interlocked.Increment(ref _nextActionId);
        byte[] mobStage = new SActionStagePacket
        {
            GameId = npc.GameId,
            X = npc.X,
            Y = npc.Y,
            Z = npc.Z,
            Heading = heading,
            TemplateId = (uint)npc.Template.TemplateId,
            SkillId = npcSkillId,
            Stage = 0,
            Speed = 1.0f,
            ProjectileSpeed = 1.0f,
            ActionId = npcActionId,
            EffectScale = 1.0f,
            Moving = false,
            DestX = session.X,
            DestY = session.Y,
            DestZ = session.Z,
            Target = session.GameId
        }.Encode();
        await _world.BroadcastInZoneAsync(npc.ZoneId, mobStage, excludeGameId: null, ct);
        _ = EndNpcActionAfterDelayAsync(npc, npcSkillId, npcActionId, heading, chosen.DurationMs, ct);

        if (chosen.HitDelayMs > 0)
        {
            _ = ApplyMonsterHitAfterDelayAsync(session, session.ZoneVisit, npc, npcSkillId, chosen, ct);
            return;
        }

        await ApplyMonsterHitAsync(session, npc, npcSkillId, ct);
    }

    private async Task ApplyMonsterHitAfterDelayAsync(
        ClientSession session, int zoneVisit, SpawnedNpc npc, ulong npcSkillId, NpcAttackSkillInfo skill, CancellationToken ct)
    {
        try
        {
            await Task.Delay(skill.HitDelayMs, ct);
            await session.RunInWorldAsync(zoneVisit, async () =>
            {
                if (!npc.Alive || !session.Alive || npc.ZoneId != session.CurrentZoneId)
                    return false;
                float hitRange = Math.Max(180f, skill.AttackRange + 90f);
                if (npc.DistanceSqTo(session.X, session.Y, session.Z) > hitRange * hitRange)
                    return false;
                await ApplyMonsterHitAsync(session, npc, npcSkillId, ct);
                return true;
            }, false, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Combat] Delayed NPC hit failed: {ex.Message}");
        }
    }

    private async Task ApplyMonsterHitAsync(ClientSession session, SpawnedNpc npc, ulong npcSkillId, CancellationToken ct)
    {
        if (!session.Alive || !npc.Alive)
            return;

        if (session.MountId != 0)
            await _worldHandlers.MountAsync(session, 0, ct);

        session.MarkCombatActivity();
        if (!session.InCombatStance)
        {
            session.InCombatStance = true;
            await _world.BroadcastInZoneAsync(session.CurrentZoneId,
                new SUserStatusPacket { GameId = session.GameId, Status = 1, BySkill = false }.Encode(), excludeGameId: null, ct);
        }

        long rawMobDamage = Math.Max(25L, npc.Template.Level * 30L + Random.Shared.Next(10, 40));
        long mobDamage = Math.Max(10L, rawMobDamage - session.BonusDefense / 4);
        long oldHp = session.CurrentHp;
        var (newHp, died) = session.ApplyDamage(mobDamage);
        if (newHp == oldHp)
            return;
        if (died)
            session.PersistProgression();

        long applied = oldHp - newHp;
        byte[] hitResult = new SEachSkillResultPacket
        {
            Source = npc.GameId,
            Owner = npc.GameId,
            Target = session.GameId,
            TemplateId = (uint)npc.Template.TemplateId,
            SkillId = npcSkillId,
            Id = Interlocked.Increment(ref _nextHitId),
            Value = applied,
            Type = 1,
            DamageType = 1,
            Crit = false
        }.Encode();
        byte[] hpPkt = new SCreatureChangeHpPacket
        {
            CurHp = newHp,
            MaxHp = session.MaxHp,
            Diff = -applied,
            Type = 0,
            Target = session.GameId,
            Source = npc.GameId,
            Crit = false
        }.Encode();
        await session.SendPacketAsync(hitResult, ct);
        await _world.BroadcastInZoneAsync(session.CurrentZoneId, hpPkt, excludeGameId: null, ct);
        await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);

        if (died)
        {
            Console.WriteLine($"[Session {session.SessionId}] Player '{session.ActiveCharacter?.Name}' died to '{npc.Template.Name}'.");
            byte[] life = new SCreatureLifePacket
            {
                GameId = session.GameId,
                X = session.X,
                Y = session.Y,
                Z = session.Z,
                Alive = false,
                Res = false
            }.Encode();
            await _world.BroadcastInZoneAsync(session.CurrentZoneId, life, excludeGameId: null, ct);
            await session.SendPacketAsync(new SShowReviveUiPacket().Encode(), ct);
        }
    }

    internal static ulong EncodeNpcActionSkillId(int huntingZoneId, int skillId) =>
        (1UL << 32)
        | (1UL << 28)
        | (((ulong)huntingZoneId & 0xFFFUL) << 16)
        | ((ulong)skillId & 0xFFFFUL);

    private async Task EndNpcActionAfterDelayAsync(SpawnedNpc npc, ulong skillId, uint actionId, short heading, int delayMs, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delayMs, ct);
            if (!npc.Alive)
                return;
            byte[] end = new SActionEndPacket
            {
                GameId = npc.GameId,
                X = npc.X,
                Y = npc.Y,
                Z = npc.Z,
                Heading = heading,
                TemplateId = (uint)npc.Template.TemplateId,
                SkillId = skillId,
                Type = 0,
                ActionId = actionId
            }.Encode();
            await _world.BroadcastInZoneAsync(npc.ZoneId, end, excludeGameId: null, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Combat] NPC action {actionId} failed to end: {ex.Message}");
        }
    }
}
