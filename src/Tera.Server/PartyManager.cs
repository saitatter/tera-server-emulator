// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Server;

public sealed record PartyMember(ClientSession Session, ulong GameId, int CharacterId, string Name, int Class);

public sealed record PartyGroup(ulong Id, ulong LeaderGameId, IReadOnlyList<PartyMember> Members);

/// <summary>
/// Owns party membership and returns snapshots for asynchronous packet delivery.
/// </summary>
public sealed class PartyManager(WorldManager world)
{
    private sealed class Party(ulong id, PartyMember leader)
    {
        public ulong Id { get; } = id;
        public ulong LeaderGameId { get; set; } = leader.GameId;
        public List<PartyMember> Members { get; } = [leader];

        public PartyGroup Snapshot() => new(Id, LeaderGameId, Members.ToArray());
    }

    private readonly object _lock = new();
    private readonly Dictionary<ulong, Party> _byMember = new();
    private ulong _nextPartyId;

    internal ulong GetPartyId(ulong gameId)
    {
        lock (_lock)
            return _byMember.TryGetValue(gameId, out var party) ? party.Id : 0;
    }

    internal PartyMember[] GetMembers(ulong gameId)
    {
        lock (_lock)
            return _byMember.TryGetValue(gameId, out var party) ? party.Members.ToArray() : [];
    }

    public PartyGroup? TryAddMember(ClientSession leader, ClientSession invitee, ulong inviteeGameId)
    {
        lock (_lock)
        {
            if (leader.GameId == inviteeGameId || _byMember.ContainsKey(inviteeGameId)
                || leader.ActiveCharacter is not { } leaderCharacter || invitee.ActiveCharacter is not { } inviteeCharacter
                || ClientSession.CharacterGameId(inviteeCharacter.Id) != inviteeGameId
                || !world.IsOnline(leader, leader.GameId) || !world.IsOnline(invitee, inviteeGameId))
                return null;

            if (!_byMember.TryGetValue(leader.GameId, out var party))
            {
                party = new Party(++_nextPartyId,
                    new PartyMember(leader, leader.GameId, leaderCharacter.Id, leaderCharacter.Name, leaderCharacter.Class));
                _byMember.Add(leader.GameId, party);
            }

            if (party.LeaderGameId != leader.GameId || party.Members.Count >= 5)
                return null;

            party.Members.Add(new PartyMember(invitee, inviteeGameId, inviteeCharacter.Id, inviteeCharacter.Name, inviteeCharacter.Class));
            _byMember.Add(inviteeGameId, party);
            return party.Snapshot();
        }
    }

    public (PartyGroup? Remaining, IReadOnlyList<PartyMember> Removed) Leave(ClientSession session)
    {
        lock (_lock)
        {
            if (!_byMember.TryGetValue(session.GameId, out var party))
                return (null, []);

            var member = party.Members.Find(m => m.Session == session && m.GameId == session.GameId);
            return member is null ? (null, []) : Remove(party, member);
        }
    }

    public (PartyGroup? Remaining, IReadOnlyList<PartyMember> Removed) Kick(ClientSession leader, uint characterId)
    {
        lock (_lock)
        {
            if (!_byMember.TryGetValue(leader.GameId, out var party) || party.LeaderGameId != leader.GameId)
                return (null, []);

            var member = party.Members.Find(m => m.CharacterId == characterId && m.Session != leader);
            return member is null ? (null, []) : Remove(party, member);
        }
    }

    public IReadOnlyList<PartyMember> Dismiss(ClientSession leader)
    {
        lock (_lock)
        {
            if (!_byMember.TryGetValue(leader.GameId, out var party) || party.LeaderGameId != leader.GameId)
                return [];

            foreach (var member in party.Members)
                _byMember.Remove(member.GameId);
            return party.Members.ToArray();
        }
    }

    public PartyGroup? TransferLeadership(ClientSession leader, uint targetCharacterId)
    {
        lock (_lock)
        {
            if (!_byMember.TryGetValue(leader.GameId, out var party) || party.LeaderGameId != leader.GameId)
                return null;

            var nextLeader = party.Members.Find(m => m.CharacterId == targetCharacterId && m.GameId != leader.GameId);
            if (nextLeader is null)
                return null;

            party.LeaderGameId = nextLeader.GameId;
            return party.Snapshot();
        }
    }

    private (PartyGroup? Remaining, IReadOnlyList<PartyMember> Removed) Remove(Party party, PartyMember member)
    {
        _byMember.Remove(member.GameId);
        party.Members.Remove(member);
        if (party.Members.Count == 1)
        {
            var last = party.Members[0];
            _byMember.Remove(last.GameId);
            return (null, [member, last]);
        }

        if (party.LeaderGameId == member.GameId)
            party.LeaderGameId = party.Members[0].GameId;

        return (party.Snapshot(), [member]);
    }
}
