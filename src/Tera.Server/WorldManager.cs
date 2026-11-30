// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;

namespace Tera.Server;

/// <summary>
/// Tracks active in-world player sessions and handles zone-scoped broadcasts.
/// </summary>
public sealed class WorldManager
{
    private readonly ConcurrentDictionary<ulong, ClientSession> _sessions = new();

    public void Join(ulong gameId, ClientSession session) => _sessions[gameId] = session;

    public void Leave(ulong gameId) => _sessions.TryRemove(gameId, out _);

    public IReadOnlyList<ClientSession> GetOnlineSessions() => _sessions.Values.ToList();

    public IReadOnlyList<ClientSession> GetSessionsInZone(int zoneId, ulong? excludeGameId = null) =>
        _sessions.Values
            .Where(s => s.ActiveCharacter is not null
                && s.CurrentZoneId == zoneId
                && (!excludeGameId.HasValue || s.GameId != excludeGameId.Value))
            .ToList();

    public ClientSession? FindByCharacterName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return _sessions.Values.FirstOrDefault();

        return _sessions.Values.FirstOrDefault(s =>
            s.ActiveCharacter is not null &&
            string.Equals(s.ActiveCharacter.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    public async Task BroadcastAllAsync(byte[] packet, CancellationToken ct)
    {
        foreach (var session in _sessions.Values)
        {
            try { await session.SendPacketAsync(packet, ct); } catch { }
        }
    }

    public async Task BroadcastInZoneAsync(
        int zoneId,
        byte[] packet,
        ulong? excludeGameId,
        CancellationToken ct)
    {
        foreach (var (id, session) in _sessions)
        {
            if (excludeGameId.HasValue && id == excludeGameId.Value)
                continue;

            if (session.CurrentZoneId != zoneId)
                continue;

            try
            {
                await session.SendPacketAsync(packet, ct);
            }
            catch
            {
                // Ignore disconnected peer during broadcast
            }
        }
    }
}
