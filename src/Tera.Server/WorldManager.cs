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
