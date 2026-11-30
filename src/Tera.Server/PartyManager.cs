// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Server;

public sealed class PartyGroup
{
    public ulong PartyId { get; }
    public ulong LeaderGameId { get; set; }
    public List<ClientSession> Members { get; } = [];

    public PartyGroup(ulong partyId, ClientSession leader)
    {
        PartyId = partyId;
        LeaderGameId = leader.GameId;
        Members.Add(leader);
    }
}

/// <summary>
/// Manages active player parties (creation, invitations, kicking, leaving, disbanding).
/// </summary>
public sealed class PartyManager
{
    private readonly object _lock = new();
    private readonly Dictionary<ulong, PartyGroup> _byMember = new();
    private ulong _nextPartyId = 1;

    public PartyGroup? GetParty(ulong memberGameId)
    {
        lock (_lock)
            return _byMember.TryGetValue(memberGameId, out var party) ? party : null;
    }

    public PartyGroup AddOrCreateParty(ClientSession leader, ClientSession invitee)
    {
        lock (_lock)
        {
            if (!_byMember.TryGetValue(leader.GameId, out var party))
            {
                party = new PartyGroup(_nextPartyId++, leader);
                _byMember[leader.GameId] = party;
            }

            if (party.Members.Count < 5 && !_byMember.ContainsKey(invitee.GameId))
            {
                party.Members.Add(invitee);
                _byMember[invitee.GameId] = party;
            }

            return party;
        }
    }

    public (PartyGroup? RemainingParty, IReadOnlyList<ClientSession> Removed) Leave(ulong memberGameId)
    {
        lock (_lock)
        {
            if (!_byMember.TryGetValue(memberGameId, out var party))
                return (null, []);

            var leaving = party.Members.FirstOrDefault(m => m.GameId == memberGameId);
            if (leaving is null)
                return (null, []);

            party.Members.Remove(leaving);
            _byMember.Remove(memberGameId);

            if (party.Members.Count <= 1)
            {
                var removed = new List<ClientSession> { leaving };
                foreach (var m in party.Members)
                {
                    _byMember.Remove(m.GameId);
                    removed.Add(m);
                }
                party.Members.Clear();
                return (null, removed);
            }

            if (party.LeaderGameId == memberGameId)
                party.LeaderGameId = party.Members[0].GameId;

            return (party, [leaving]);
        }
    }

    public IReadOnlyList<ClientSession> Dismiss(ulong leaderGameId)
    {
        lock (_lock)
        {
            if (!_byMember.TryGetValue(leaderGameId, out var party) || party.LeaderGameId != leaderGameId)
                return [];

            var all = party.Members.ToList();
            foreach (var m in all)
                _byMember.Remove(m.GameId);
            party.Members.Clear();
            return all;
        }
    }
}
