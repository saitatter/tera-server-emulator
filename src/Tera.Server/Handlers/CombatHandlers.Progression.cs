// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed partial class CombatHandlers
{
    private readonly ConcurrentDictionary<int, HashSet<int>> _fallbackCrests = new();

    [PacketHandler(GameOpcode.C_SKILL_LEARN_LIST)]
    public Task OnSkillLearnList(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return session.SendPacketAsync(new SSkillLearnListPacket().Encode(), ct);

        var learned = _inventoryHandlers?.GetLearnedSkills(character.Id).ToHashSet() ?? [];
        var entries = _catalog.GetSkillsForClass(character.Class, 70, session.TemplateId)
            .Where(s => s.RequiredLevel > session.Level && !learned.Contains(s.SkillId))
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
        if (session.ActiveCharacter is not { } character || packet.Length < 13)
            return;

        var req = CSkillLearnRequestPacket.Decode(packet);
        if (req.Id == 0)
            return;

        var classSkills = _catalog.GetSkillsForClass(character.Class, 70, session.TemplateId);
        if (classSkills.Count > 0)
        {
            var match = classSkills.FirstOrDefault(s => s.SkillId == req.Id);
            if (match is not null)
            {
                long cost = match.RequiredLevel * 100L;
                if (session.Level < match.RequiredLevel || session.Money < cost)
                {
                    await session.SendPacketAsync(new SSkillLearnResultPacket
                    {
                        Success = false,
                        Forced = false,
                        OldSkill = 0,
                        NewSkill = req.Id
                    }.Encode(), ct);
                    return;
                }

                if (cost > 0)
                {
                    session.AddMoney(-cost);
                    if (_inventoryHandlers is not null)
                        await _inventoryHandlers.SendInventoryAsync(session, ct);
                }
            }
        }

        await _worldHandlers.LearnSkillAsync(session, req.Id, ct);
        await session.SendPacketAsync(new SSkillLearnResultPacket
        {
            Success = true,
            Forced = false,
            OldSkill = 0,
            NewSkill = req.Id
        }.Encode(), ct);
    }

    [PacketHandler(GameOpcode.C_CREST_APPLY)]
    public Task OnCrestApply(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return Task.CompletedTask;

        var req = CCrestApplyPacket.Decode(packet);
        if (_inventoryStore is not null)
        {
            _inventoryStore.SetCrestActive(character.Id, req.Id, req.Enable);
        }
        else
        {
            var set = _fallbackCrests.GetOrAdd(character.Id, _ => []);
            lock (set)
            {
                if (req.Enable) set.Add(req.Id);
                else set.Remove(req.Id);
            }
        }
        return session.SendPacketAsync(new SCrestApplyPacket { Id = req.Id, Enable = req.Enable }.Encode(), ct);
    }

    [PacketHandler(GameOpcode.C_CREST_APPLY_LIST)]
    public Task OnCrestApplyList(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return Task.CompletedTask;

        if (packet.Length >= 9)
        {
            var reader = new PacketReader(packet);
            ushort count = reader.ReadUInt16();
            ushort offset = reader.ReadUInt16();
            if (count > 0 && count <= 64 && offset >= 9)
            {
                var parsed = new List<int>(count);
                for (int i = 0; i < count && offset >= 9 && offset + 8 <= packet.Length; i++)
                {
                    var entryReader = new PacketReader(packet) { Position = offset };
                    _ = entryReader.ReadUInt16(); // here
                    ushort next = entryReader.ReadUInt16();
                    int crestId = entryReader.ReadInt32();
                    if (crestId > 0)
                        parsed.Add(crestId);
                    if (next <= offset)
                        break;
                    offset = next;
                }

                if (parsed.Count > 0)
                    ReplaceActiveCrests(character.Id, parsed);
            }
        }

        return SendCrestInfoAsync(session, ct);
    }

    [PacketHandler(GameOpcode.C_CREST_DISAPPLY_ALL)]
    public Task OnCrestDisapplyAll(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return Task.CompletedTask;

        ReplaceActiveCrests(character.Id, []);
        return SendCrestInfoAsync(session, ct);
    }

    public Task SendCrestInfoAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return Task.CompletedTask;

        int[] activeIds = GetActiveCrests(character.Id);
        return session.SendPacketAsync(new SCrestInfoPacket
        {
            Points = 55,
            PointsActive = activeIds.Length * 3,
            Crests = activeIds.Select(id => new CrestEntry { Id = id, Enable = true }).ToArray()
        }.Encode(), ct);
    }

    private int[] GetActiveCrests(int characterId)
    {
        if (_inventoryStore is not null)
            return _inventoryStore.GetActiveCrests(characterId).ToArray();

        var set = _fallbackCrests.GetOrAdd(characterId, _ => []);
        lock (set)
            return set.OrderBy(id => id).ToArray();
    }

    private void ReplaceActiveCrests(int characterId, IEnumerable<int> crestIds)
    {
        if (_inventoryStore is not null)
        {
            _inventoryStore.ReplaceActiveCrests(characterId, crestIds);
            return;
        }

        var set = _fallbackCrests.GetOrAdd(characterId, _ => []);
        lock (set)
        {
            set.Clear();
            foreach (int id in crestIds)
            {
                if (id > 0)
                    set.Add(id);
            }
        }
    }

    private async Task ResolveSkillHitsAsync(
        ClientSession session,
        ulong skillId,
        IReadOnlyList<SpawnedNpc> targets,
        CancellationToken ct,
        float impactMultiplier = 1f)
    {
        var cast = _catalog.FindPlayerSkill(session.TemplateId, (uint)(skillId & 0x0FFFFFFF));
        float multiplier = Math.Clamp((cast?.DamageMultiplier ?? 1f) * impactMultiplier, 0f, 100f);
        if (!float.IsFinite(multiplier) || multiplier <= 0f)
            return;
        foreach (var npc in targets)
        {
            bool isCrit = Random.Shared.Next(10_000) < (cast?.CriticalChanceBasisPoints ?? 2500);
            long baseDamage = 150L + session.Level * 85L + session.BonusAttack + Random.Shared.Next(0, 80 + session.Level * 15);
            long damage = (long)Math.Round(baseDamage * multiplier * (isCrit ? 2 : 1));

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
        float partyRange = session.Config.Gameplay.PartyCreditRange;
        var peers = _parties is not null && partyRange > 0f
            ? _parties.GetMembers(session.GameId).Where(member => member.GameId != session.GameId
                && _world.FindPresence(member.GameId) is { } presence && presence.Space == npc.Space
                && member.Session.Alive && npc.DistanceSqTo(member.Session.X, member.Session.Y, member.Session.Z) <= partyRange * partyRange)
                .ToArray()
            : [];
        long share = Math.Max(1L, baseXp / (peers.Length + 1));
        foreach (var member in peers)
            _ = CreditPartyKillAsync(member, member.Session.ZoneVisit, npc, share, ct);

        await AwardKillExperienceAsync(session, npc, share, ct);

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

    private async Task CreditPartyKillAsync(PartyMember member, int zoneVisit, SpawnedNpc npc, long baseXp, CancellationToken ct)
    {
        try
        {
            await member.Session.RunInWorldAsync(zoneVisit, async () =>
            {
                if (!member.Session.Alive || member.Session.GameId != member.GameId || member.Session.Space != npc.Space)
                    return false;
                await AwardKillExperienceAsync(member.Session, npc, baseXp, ct);
                if (_quests is not null)
                    await _quests.OnPartyMonsterKilledAsync(member.Session, npc, ct);
                return true;
            }, false, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Combat] Party kill credit failed for {member.CharacterId}: {ex.Message}");
        }
    }

    private async Task AwardKillExperienceAsync(ClientSession session, SpawnedNpc npc, long baseXp, CancellationToken ct)
    {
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
            NextLevelExp = session.Player.ExperienceThreshold(session.Level)
        }.Encode(), ct);

        if (leveledUp)
        {
            await _world.BroadcastInZoneAsync(session.Space,
                new SUserLevelupPacket { GameId = session.GameId, Level = session.Level }.Encode(),
                excludeGameId: null, ct);
            await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
            await _worldHandlers.SendSkillListAsync(session, ct);
            await session.SendSystemChatAsync($"Level Up! You are now level {session.Level}.", ct);
        }

    }
}
