// SPDX-License-Identifier: AGPL-3.0-only

using Tera.DataCenter;
using Tera.Protocol.Generated;

namespace Tera.Server.Handlers;

public sealed partial class CombatHandlers
{
    internal async Task HandleMonsterRetaliationAsync(ClientSession session, SpawnedNpc npc, CancellationToken ct)
    {
        if (!session.Alive || !npc.Alive)
            return;

        short heading = (short)(MathF.Atan2(session.Y - npc.Y, session.X - npc.X) * (32768f / MathF.PI));
        var skills = _catalog.GetNpcAttackSkills(npc.Template.HuntingZoneId, npc.Template.TemplateId);
        var chosen = ChooseNpcAttack(session, npc, skills);
        if (chosen is null)
            return;
        npc.SetPosition(npc.X, npc.Y, npc.Z, heading);
        float endX = npc.X;
        float endY = npc.Y;
        float endZ = npc.Z;
        bool hasRootMotion = MathF.Abs(chosen.RootMotionDistance) >= 1f;
        if (hasRootMotion)
        {
            float rad = heading * (MathF.PI / 32768f);
            float moveDist = chosen.RootMotionDistance;
            if (moveDist > 0f)
            {
                float distToTarget = MathF.Sqrt(npc.DistanceSqTo(session.X, session.Y, session.Z));
                moveDist = MathF.Min(moveDist, MathF.Max(0f, distToTarget - 35f));
            }
            endX = npc.X + MathF.Cos(rad) * moveDist;
            endY = npc.Y + MathF.Sin(rad) * moveDist;
        }
        var animSeq = hasRootMotion && chosen.AnimSeqs.Length > 0
            ? chosen.AnimSeqs.Select(s => new ActionStageAnimSeq
            {
                Duration = s.DurationMs,
                XyRate = s.XyRate,
                ZRate = s.ZRate,
                Distance = s.Distance
            }).ToArray()
            : [];
        ulong npcSkillId = EncodeNpcActionSkillId(npc.Template.HuntingZoneId, chosen.SkillId);
        uint npcActionId = Interlocked.Increment(ref _nextActionId);
        byte[] mobStage = new SActionStagePacket
        {
            AnimSeq = animSeq,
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
            Moving = hasRootMotion,
            DestX = endX,
            DestY = endY,
            DestZ = endZ,
            Target = session.GameId
        }.Encode();
        await _world.BroadcastInZoneAsync(npc.Space, mobStage, excludeGameId: null, ct);
        _ = EndNpcActionAfterDelayAsync(npc, npcSkillId, npcActionId, endX, endY, endZ, heading, chosen.DurationMs, ct);

        var impacts = chosen.Impacts.Length > 0 ? chosen.Impacts : [new SkillImpact(chosen.HitDelayMs, [])];
        foreach (var impact in impacts)
        {
            if (impact.DelayMs > 0)
                _ = ApplyMonsterHitAfterDelayAsync(session, session.ZoneVisit, npc, npcSkillId, chosen, impact, heading, ct);
            else if (IsInsideNpcImpact(session, npc, chosen, impact, heading))
                await ApplyMonsterHitAsync(session, npc, npcSkillId, chosen.DamageMultiplier * impact.DamageMultiplier, ct);
        }
    }

    private static NpcAttackSkillInfo? ChooseNpcAttack(ClientSession target, SpawnedNpc npc, IReadOnlyList<NpcAttackSkillInfo> skills)
    {
        long now = Environment.TickCount64;
        if (npc.Behavior?.Attacks is { Length: > 0 } choices)
        {
            double hpPercent = npc.CurrentHp * 100.0 / npc.MaxHp;
            float distance = npc.DistanceSqTo(target.X, target.Y, target.Z);
            foreach (var choice in choices)
            {
                if (hpPercent > choice.MaxHpPercent || choice.MaxRange <= 0f || distance > choice.MaxRange * choice.MaxRange)
                    continue;
                var skill = skills.FirstOrDefault(skill => skill.SkillId == choice.SkillId);
                if (skill is not null && IsNpcAttackInRange(target, npc, skill)
                    && npc.TryBeginAttack(now, target.GameId, skill.SkillId, skill.DurationMs, Math.Max(0, choice.CooldownMs)))
                    return skill;
            }
            return null;
        }

        var candidates = skills.Count > 0
            ? skills.Where(skill => IsNpcAttackInRange(target, npc, skill)).ToArray()
            : [new NpcAttackSkillInfo(1101, DurationMs: 1400, HitDelayMs: 0, AttackRange: npc.AttackRange)];
        if (candidates.Length == 0)
            return null;
        var chosen = candidates[Random.Shared.Next(candidates.Length)];
        return npc.TryBeginAttack(now, target.GameId, chosen.SkillId, Math.Max(chosen.DurationMs, 2000), 2000)
            ? chosen : null;
    }

    private static bool IsNpcAttackInRange(ClientSession target, SpawnedNpc npc, NpcAttackSkillInfo skill) =>
        npc.DistanceSqTo(target.X, target.Y, target.Z) <= skill.AttackRange * skill.AttackRange;

    private async Task ApplyMonsterHitAfterDelayAsync(
        ClientSession session, int zoneVisit, SpawnedNpc npc, ulong npcSkillId, NpcAttackSkillInfo skill,
        SkillImpact impact, short heading, CancellationToken ct)
    {
        try
        {
            await Task.Delay(impact.DelayMs, ct);
            await session.RunInWorldAsync(zoneVisit, async () =>
            {
                if (!npc.Alive || !session.Alive || npc.Space != session.Space)
                    return false;
                if (!IsInsideNpcImpact(session, npc, skill, impact, heading))
                    return false;
                await ApplyMonsterHitAsync(session, npc, npcSkillId, skill.DamageMultiplier * impact.DamageMultiplier, ct);
                return true;
            }, false, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Combat] Delayed NPC hit failed: {ex.Message}");
        }
    }

    private static bool IsInsideNpcImpact(ClientSession session, SpawnedNpc npc, NpcAttackSkillInfo skill, SkillImpact impact, short heading)
    {
        if (impact.Areas.Length > 0)
            return impact.Areas.Any(area => area.Contains(npc.X, npc.Y, npc.Z, heading, session.X, session.Y, session.Z));
        float hitRange = Math.Max(180f, skill.AttackRange + 90f);
        return npc.DistanceSqTo(session.X, session.Y, session.Z) <= hitRange * hitRange;
    }

    private async Task ApplyMonsterHitAsync(ClientSession session, SpawnedNpc npc, ulong npcSkillId, float multiplier, CancellationToken ct)
    {
        if (!session.Alive || !npc.Alive || !float.IsFinite(multiplier) || multiplier <= 0f)
            return;

        if (session.MountId != 0)
            await _worldHandlers.MountAsync(session, 0, ct);

        session.MarkCombatActivity();
        if (!session.InCombatStance)
        {
            session.InCombatStance = true;
            await _world.BroadcastInZoneAsync(session.Space,
                new SUserStatusPacket { GameId = session.GameId, Status = 1, BySkill = false }.Encode(), excludeGameId: null, ct);
        }

        long rawMobDamage = (long)Math.Round(Math.Max(25L, npc.Template.Level * 30L + Random.Shared.Next(10, 40))
            * Math.Min(100f, multiplier));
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
        await _world.BroadcastInZoneAsync(session.Space, hpPkt, excludeGameId: null, ct);
        await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
        await _worldHandlers.BroadcastPartyVitalsAsync(session, hpChanged: true, mpChanged: false, ct);

        if (died)
        {
            Console.WriteLine($"[Session {session.SessionId}] Player '{session.ActiveCharacter?.Name}' died to '{npc.Template.Name}'.");
            await _worldHandlers.ClearAbnormalitiesAsync(session, ct);
            byte[] life = new SCreatureLifePacket
            {
                GameId = session.GameId,
                X = session.X,
                Y = session.Y,
                Z = session.Z,
                Alive = false,
                Res = false
            }.Encode();
            await _world.BroadcastInZoneAsync(session.Space, life, excludeGameId: null, ct);
            await session.SendPacketAsync(new SShowReviveUiPacket().Encode(), ct);
        }
    }

    internal static ulong EncodeNpcActionSkillId(int huntingZoneId, int skillId) =>
        (1UL << 32)
        | (1UL << 28)
        | (((ulong)huntingZoneId & 0xFFFUL) << 16)
        | ((ulong)skillId & 0xFFFFUL);

    private async Task EndNpcActionAfterDelayAsync(
        SpawnedNpc npc, ulong skillId, uint actionId,
        float endX, float endY, float endZ, short heading, int delayMs, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delayMs, ct);
            if (!npc.Alive)
                return;
            if (ClientSession.IsWorldPosition(endX, endY, endZ))
                npc.SetPosition(endX, endY, endZ, heading);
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
            await _world.BroadcastInZoneAsync(npc.Space, end, excludeGameId: null, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Combat] NPC action {actionId} failed to end: {ex.Message}");
        }
    }
}
