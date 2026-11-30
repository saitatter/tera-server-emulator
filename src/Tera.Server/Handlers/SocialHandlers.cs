// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Database;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed class SocialHandlers
{
    private readonly WorldManager _world;
    private readonly PartyManager _parties;
    private readonly IFriendStore _friends;

    public SocialHandlers(WorldManager world, PartyManager parties, IFriendStore friends)
    {
        _world = world;
        _parties = parties;
        _friends = friends;
    }

    [PacketHandler(GameOpcode.C_SOCIAL)]
    public Task OnSocial(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return Task.CompletedTask;

        var req = CSocialPacket.Decode(packet);
        Console.WriteLine($"[Session {session.SessionId}] Emote {req.Emote} by '{session.ActiveCharacter.Name}'");
        byte[] wire = new SSocialPacket { Target = session.GameId, Animation = req.Emote }.Encode();
        return _world.BroadcastInZoneAsync(session.CurrentZoneId, wire, excludeGameId: null, ct);
    }

    [PacketHandler(GameOpcode.C_REVIVE_NOW)]
    public async Task OnReviveNow(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        session.RestoreFullVitals();
        session.PersistProgression();

        byte[] life = new SCreatureLifePacket
        {
            GameId = session.GameId,
            X = session.X,
            Y = session.Y,
            Z = session.Z,
            Alive = true,
            Res = true
        }.Encode();

        await _world.BroadcastInZoneAsync(session.CurrentZoneId, life, excludeGameId: null, ct);
        await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
    }

    [PacketHandler(GameOpcode.C_WHISPER)]
    public async Task OnWhisper(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        var req = CWhisperPacket.Decode(packet);
        var target = _world.FindByCharacterName(req.Target);
        if (target is null || target.ActiveCharacter is null)
        {
            await session.SendSystemChatAsync($"Player '{req.Target}' is not online.", ct);
            return;
        }

        byte[] wire = new SWhisperPacket
        {
            Name = session.ActiveCharacter.Name,
            Recipient = target.ActiveCharacter.Name,
            Message = req.Message,
            GameId = session.GameId
        }.Encode();

        await session.SendPacketAsync(wire, ct);
        if (target.GameId != session.GameId)
            await target.SendPacketAsync(wire, ct);
    }

    public async Task<string> InviteToPartyAsync(ClientSession leader, string targetName, CancellationToken ct)
    {
        if (leader.ActiveCharacter is null)
            return "Not in world.";

        var target = _world.FindByCharacterName(targetName);
        if (target is null || target.ActiveCharacter is null)
            return $"Player '{targetName}' is not online.";
        if (target.GameId == leader.GameId)
            return "Cannot invite yourself to a party.";

        var party = _parties.AddOrCreateParty(leader, target);
        await BroadcastPartyStateAsync(party, ct);
        return $"Added {target.ActiveCharacter.Name} to party ({party.Members.Count} members).";
    }

    [PacketHandler(GameOpcode.C_LEAVE_PARTY)]
    public async Task OnLeaveParty(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var (remaining, removed) = _parties.Leave(session.GameId);
        byte[] leavePkt = new SLeavePartyPacket().Encode();
        foreach (var m in removed)
            await m.SendPacketAsync(leavePkt, ct);

        if (remaining is not null)
            await BroadcastPartyStateAsync(remaining, ct);
    }

    [PacketHandler(GameOpcode.C_DISMISS_PARTY)]
    public async Task OnDismissParty(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var members = _parties.Dismiss(session.GameId);
        byte[] leavePkt = new SLeavePartyPacket().Encode();
        foreach (var m in members)
            await m.SendPacketAsync(leavePkt, ct);
    }

    [PacketHandler(GameOpcode.C_BAN_PARTY_MEMBER)]
    public async Task OnBanPartyMember(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CBanPartyMemberPacket.Decode(packet);
        var party = _parties.GetParty(session.GameId);
        if (party is null || party.LeaderGameId != session.GameId)
            return;

        var target = party.Members.FirstOrDefault(m => m.ActiveCharacter is not null && (uint)m.ActiveCharacter.Id == req.PlayerId);
        if (target is null)
            return;

        var (remaining, removed) = _parties.Leave(target.GameId);
        byte[] leavePkt = new SLeavePartyPacket().Encode();
        foreach (var m in removed)
            await m.SendPacketAsync(leavePkt, ct);

        if (remaining is not null)
            await BroadcastPartyStateAsync(remaining, ct);
    }

    [PacketHandler(GameOpcode.C_UPDATE_FRIEND_INFO)]
    public Task OnUpdateFriendInfo(ClientSession session, byte[] packet, CancellationToken ct) =>
        SendFriendListAsync(session, ct);

    [PacketHandler(GameOpcode.C_ADD_FRIEND)]
    public async Task OnAddFriend(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        var req = CAddFriendPacket.Decode(packet);
        if (string.IsNullOrWhiteSpace(req.Name))
            return;

        int friendId = _friends.AddFriend(session.ActiveCharacter.Id, req.Name);
        var peer = _world.FindByCharacterName(req.Name);

        await session.SendPacketAsync(new SAddFriendPacket
        {
            Name = req.Name.Trim(),
            Id = (uint)friendId,
            Level = (uint)(peer?.Level ?? 1),
            Race = (uint)(peer?.ActiveCharacter?.Race ?? 0),
            Class = (uint)(peer?.ActiveCharacter?.Class ?? 0),
            Gender = (uint)(peer?.ActiveCharacter?.Gender ?? 0)
        }.Encode(), ct);

        await SendFriendListAsync(session, ct);
    }

    [PacketHandler(GameOpcode.C_DELETE_FRIEND)]
    public async Task OnDeleteFriend(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        var req = CDeleteFriendPacket.Decode(packet);
        if (_friends.RemoveFriend(session.ActiveCharacter.Id, (int)req.Id))
        {
            await session.SendPacketAsync(new SDeleteFriendPacket { Id = req.Id }.Encode(), ct);
            await SendFriendListAsync(session, ct);
        }
    }

    public Task SendFriendListAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return Task.CompletedTask;

        var records = _friends.GetFriends(session.ActiveCharacter.Id);
        var entries = records.Select(f =>
        {
            var online = _world.FindByCharacterName(f.FriendName);
            return new FriendEntry
            {
                Name = f.FriendName,
                Id = (uint)f.FriendId,
                Level = (uint)(online?.Level ?? 1),
                Race = (uint)(online?.ActiveCharacter?.Race ?? 0),
                Class = (uint)(online?.ActiveCharacter?.Class ?? 0),
                Gender = (uint)(online?.ActiveCharacter?.Gender ?? 0),
                Status = online is not null ? 0u : 2u
            };
        }).ToList();

        return session.SendPacketAsync(new SFriendListPacket { Friends = entries }.Encode(), ct, quiet: true);
    }

    private static async Task BroadcastPartyStateAsync(PartyGroup party, CancellationToken ct)
    {
        var leader = party.Members.FirstOrDefault(m => m.GameId == party.LeaderGameId) ?? party.Members[0];
        var entries = party.Members
            .Where(m => m.ActiveCharacter is not null)
            .Select((m, idx) => new PartyMemberEntry
            {
                Name = m.ActiveCharacter!.Name,
                ServerId = 1,
                PlayerId = (uint)m.ActiveCharacter.Id,
                Level = (uint)m.Level,
                Class = (uint)m.ActiveCharacter.Class,
                Online = true,
                GameId = m.GameId,
                Order = idx,
                CanInvite = m.GameId == party.LeaderGameId
            })
            .ToList();

        byte[] listPkt = new SPartyMemberListPacket
        {
            Members = entries,
            LeaderServerId = 1,
            LeaderPlayerId = (uint)(leader.ActiveCharacter?.Id ?? 0)
        }.Encode();

        foreach (var m in party.Members)
        {
            await m.SendPacketAsync(listPkt, ct);
            foreach (var other in party.Members)
            {
                if (other.ActiveCharacter is null) continue;
                await m.SendPacketAsync(new SPartyMemberStatUpdatePacket
                {
                    ServerId = 1,
                    PlayerId = (uint)other.ActiveCharacter.Id,
                    CurHp = other.CurrentHp,
                    CurMp = other.CurrentMp,
                    MaxHp = other.MaxHp,
                    MaxMp = other.MaxMp,
                    Level = (short)other.Level,
                    Alive = other.Alive
                }.Encode(), ct, quiet: true);
            }
        }
    }
}
