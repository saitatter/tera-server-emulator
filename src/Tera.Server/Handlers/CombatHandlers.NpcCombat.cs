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
