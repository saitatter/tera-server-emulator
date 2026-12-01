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
    private readonly WorldHandlers _worldHandlers;
    private readonly SemaphoreSlim _partyUpdates = new(1, 1);

    public SocialHandlers(WorldManager world, PartyManager parties, IFriendStore friends, WorldHandlers worldHandlers)
    {
        _world = world;
        _parties = parties;
        _friends = friends;
        _worldHandlers = worldHandlers;
    }

    [PacketHandler(GameOpcode.C_SOCIAL)]
    public Task OnSocial(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return Task.CompletedTask;

        var req = CSocialPacket.Decode(packet);
        Console.WriteLine($"[Session {session.SessionId}] Emote {req.Emote} by '{session.ActiveCharacter.Name}'");
        byte[] wire = new SSocialPacket { Target = session.GameId, Animation = req.Emote }.Encode();
        return _world.BroadcastInZoneAsync(session.Space, wire, excludeGameId: null, ct);
    }

    [PacketHandler(GameOpcode.C_REVIVE_NOW)]
    public async Task OnReviveNow(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || session.Alive)
            return;

        var request = CReviveNowPacket.Decode(packet);
        if (request.Type is not (0u or 1u or 3u or 5u))
            return;

        session.RestoreFullVitals();
        session.PersistProgression();
        if (request.Type == 0u
            && Array.Find(session.Config.Gameplay.ReviveLocations, rule => rule.ZoneId == session.CurrentZoneId) is { } revive
            && await _worldHandlers.TeleportAsync(session, revive.Destination.ZoneId,
                revive.Destination.X, revive.Destination.Y, revive.Destination.Z, ct))
            return;

        byte[] life = new SCreatureLifePacket
        {
            GameId = session.GameId,
            X = session.X,
            Y = session.Y,
            Z = session.Z,
            Alive = true,
            Res = true
        }.Encode();

        await _world.BroadcastInZoneAsync(session.Space, life, excludeGameId: null, ct);
        await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
        await _worldHandlers.BroadcastPartyVitalsAsync(session, hpChanged: true, mpChanged: true, ct);
    }

    [PacketHandler(GameOpcode.C_WHISPER)]
    public async Task OnWhisper(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        var req = CWhisperPacket.Decode(packet);
        var target = string.IsNullOrWhiteSpace(req.Target) ? null : _world.FindByCharacterName(req.Target);
        if (target?.ActiveCharacter is not { } recipient)
        {
            await session.SendSystemChatAsync($"Player '{req.Target}' is not online.", ct);
            return;
        }

        if (target != session && IsBlockedBy(target, session.ActiveCharacter.Name))
        {
            await session.SendSystemChatAsync($"Player '{recipient.Name}' is not accepting messages from you.", ct);
            return;
        }

        byte[] wire = new SWhisperPacket
        {
            Name = session.ActiveCharacter.Name,
            Recipient = recipient.Name,
            Message = req.Message,
            GameId = session.GameId
        }.Encode();

        await session.SendPacketAsync(wire, ct);
        if (target != session)
            await _world.SendToOnlineAsync(target, ClientSession.CharacterGameId(recipient.Id), wire, ct);
    }

    public async Task<string> InviteToPartyAsync(ClientSession leader, string targetName, CancellationToken ct)
    {
        if (leader.ActiveCharacter is null)
            return "Not in world.";

        var target = _world.FindByCharacterName(targetName);
        if (target?.ActiveCharacter is not { } targetCharacter)
            return $"Player '{targetName}' is not online.";
        if (target.GameId == leader.GameId)
            return "Cannot invite yourself to a party.";

        await _partyUpdates.WaitAsync(ct);
        try
        {
            var party = _parties.TryAddMember(leader, target, ClientSession.CharacterGameId(targetCharacter.Id));
            if (party is null)
                return $"Could not add '{targetCharacter.Name}' to the party.";

            await BroadcastPartyStateAsync(party, ct);
            return $"Added {targetCharacter.Name} to party ({party.Members.Count} members).";
        }
        finally
        {
            _partyUpdates.Release();
        }
    }

    [PacketHandler(GameOpcode.C_LEAVE_PARTY)]
    public Task OnLeaveParty(ClientSession session, byte[] packet, CancellationToken ct) =>
        UpdatePartyAsync(() => _parties.Leave(session), ct);

    internal Task RemoveDepartingMemberAsync(ClientSession session, CancellationToken ct) =>
        UpdatePartyAsync(() => _parties.Leave(session), ct);

    [PacketHandler(GameOpcode.C_DISMISS_PARTY)]
    public Task OnDismissParty(ClientSession session, byte[] packet, CancellationToken ct) =>
        UpdatePartyAsync(() => (null, _parties.Dismiss(session)), ct);

    [PacketHandler(GameOpcode.C_BAN_PARTY_MEMBER)]
    public Task OnBanPartyMember(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CBanPartyMemberPacket.Decode(packet);
        return UpdatePartyAsync(() => _parties.Kick(session, req.PlayerId), ct);
    }

    private async Task UpdatePartyAsync(
        Func<(PartyGroup? Remaining, IReadOnlyList<PartyMember> Removed)> update, CancellationToken ct)
    {
        await _partyUpdates.WaitAsync(ct);
        try
        {
            var (remaining, removed) = update();
            if (removed.Count > 0)
            {
                byte[] leavePkt = new SLeavePartyPacket().Encode();
                await Task.WhenAll(removed.Select(m => _world.SendToOnlineAsync(m.Session, m.GameId, leavePkt, ct)));
                await Task.WhenAll(removed.Select(m => PublishPartyPresenceAsync(m, 0, ct)));
            }

            if (remaining is not null)
                await BroadcastPartyStateAsync(remaining, ct);
        }
        finally
        {
            _partyUpdates.Release();
        }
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

    [PacketHandler(GameOpcode.C_BLOCK_USER)]
    public Task OnBlockUser(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return Task.CompletedTask;

        var req = CBlockUserPacket.Decode(packet);
        string name = req.Name.Trim();
        if (string.IsNullOrEmpty(name) || string.Equals(name, character.Name, StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask;

        _friends.BlockUser(character.Id, name);
        return SendBlockListAsync(session, ct);
    }

    [PacketHandler(GameOpcode.C_REMOVE_BLOCKED_USER)]
    public Task OnRemoveBlockedUser(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return Task.CompletedTask;

        var req = CRemoveBlockedUserPacket.Decode(packet);
        _friends.UnblockUser(character.Id, (int)req.PlayerId);
        return SendBlockListAsync(session, ct);
    }

    public bool IsBlockedBy(ClientSession recipient, string senderName) =>
        recipient.ActiveCharacter is { } character && _friends.IsBlocked(character.Id, senderName);

    public Task SendBlockListAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return Task.CompletedTask;

        var entries = _friends.GetBlockedUsers(character.Id)
            .Select(b =>
            {
                var online = _world.FindByCharacterName(b.BlockedName);
                return new BlockedUserEntry
                {
                    Id = (uint)b.BlockId,
                    Name = b.BlockedName,
                    Level = online?.Level ?? 1,
                    Class = online?.ActiveCharacter?.Class ?? 0
                };
            })
            .ToArray();

        return session.SendPacketAsync(new SUserBlockListPacket { BlockList = entries }.Encode(), ct, quiet: true);
    }

    [PacketHandler(GameOpcode.C_CHANGE_PARTY_MANAGER)]
    public async Task OnChangePartyManager(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        var req = CChangePartyManagerPacket.Decode(packet);
        await _partyUpdates.WaitAsync(ct);
        try
        {
            var updated = _parties.TransferLeadership(session, req.PlayerId);
            if (updated is null)
                return;

            await BroadcastPartyStateAsync(updated, ct);
        }
        finally
        {
            _partyUpdates.Release();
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

    private async Task BroadcastPartyStateAsync(PartyGroup party, CancellationToken ct)
    {
        var leader = party.Members.First(m => m.GameId == party.LeaderGameId);
        var entries = party.Members
            .Select((m, idx) => new PartyMemberEntry
            {
                Name = m.Name,
                PlayerId = (uint)m.CharacterId,
                Level = (uint)m.Session.Level,
                Class = (uint)m.Class,
                Race = (uint)(m.Session.ActiveCharacter?.Race ?? 0),
                Gender = (uint)(m.Session.ActiveCharacter?.Gender ?? 0),
                Online = _world.IsOnline(m.Session, m.GameId),
                GameId = m.GameId,
                Order = idx,
                CanInvite = m.GameId == party.LeaderGameId
            })
            .ToList();

        byte[] listPkt = new SPartyMemberListPacket
        {
            Members = entries,
            PartyId = party.Id,
            LeaderPlayerId = (uint)leader.CharacterId
        }.Encode();

        foreach (var m in party.Members)
        {
            await _world.SendToOnlineAsync(m.Session, m.GameId, listPkt, ct);
            foreach (var other in party.Members)
            {
                await _world.SendToOnlineAsync(m.Session, m.GameId, new SPartyMemberStatUpdatePacket
                {
                    PlayerId = (uint)other.CharacterId,
                    CurHp = other.Session.CurrentHp,
                    CurMp = other.Session.CurrentMp,
                    MaxHp = other.Session.MaxHp,
                    MaxMp = other.Session.MaxMp,
                    Level = (short)other.Session.Level,
                    Alive = other.Session.Alive
                }.Encode(), ct, quiet: true);
            }
        }

        await Task.WhenAll(party.Members.Select(member => PublishPartyPresenceAsync(member, party.Id, ct)));
    }

    private Task PublishPartyPresenceAsync(PartyMember member, ulong partyId, CancellationToken ct)
    {
        var presence = _world.FindPresence(member.GameId);
        if (presence?.Session != member.Session)
            return Task.CompletedTask;

        byte[] packet = new SPartyInfoPacket { GameId = member.GameId, PartyId = partyId }.Encode();
        return _world.BroadcastInZoneAsync(presence.Space, packet, excludeGameId: null, ct);
    }
}
