// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Net.Sockets;
using Tera.Protocol.Generated;

namespace Tera.Server;

/// <summary>
/// Tracks character reservations separately from players visible in a loaded zone.
/// </summary>
public sealed class WorldManager
{
    internal sealed record Presence(ClientSession Session, ulong GameId, string Name, WorldSpace Space, int ZoneVisit);

    private readonly ConcurrentDictionary<ulong, ClientSession> _reserved = new();
    private readonly ConcurrentDictionary<ulong, Presence> _visible = new();
    private readonly SemaphoreSlim _visibility = new(1, 1);

    internal bool TryReserve(ulong gameId, ClientSession session) => _reserved.TryAdd(gameId, session);

    internal void Release(ulong gameId, ClientSession session) =>
        _reserved.TryRemove(new KeyValuePair<ulong, ClientSession>(gameId, session));

    internal async Task PublishAsync(ClientSession session, Func<ClientSession, byte[]> buildSpawn, CancellationToken ct)
    {
        await _visibility.WaitAsync(ct);
        try
        {
            var character = session.ActiveCharacter ?? throw new InvalidOperationException("No selected character.");
            session.Player.VisiblePeerIds.Clear();
            var presence = new Presence(session, session.GameId, character.Name, session.Space, session.ZoneVisit);
            var peers = GetZone(presence.Space, presence.GameId);
            _visible.TryAdd(presence.GameId, presence);
            session.CompleteWorldLoad();

            foreach (var peer in peers)
            {
                session.Player.VisiblePeerIds.Add(peer.GameId);
                await session.SendPacketAsync(buildSpawn(peer.Session), ct, quiet: true);
            }

            byte[] spawn = buildSpawn(session);
            await Task.WhenAll(peers.Select(peer =>
            {
                peer.Session.Player.VisiblePeerIds.Add(session.GameId);
                return SendToPresenceAsync(peer, spawn, ct, quiet: true);
            }));
        }
        finally
        {
            _visibility.Release();
        }
    }

    internal async Task HideAsync(ClientSession session, CancellationToken ct)
    {
        await _visibility.WaitAsync(CancellationToken.None);
        try
        {
            if (!_visible.TryGetValue(session.GameId, out var presence) || presence.Session != session)
                return;

            _visible.TryRemove(presence.GameId, out _);
            session.Player.VisiblePeerIds.Clear();
            foreach (var peer in GetZone(presence.Space, presence.GameId))
                peer.Session.Player.VisiblePeerIds.Remove(presence.GameId);
            byte[] despawn = new SDespawnUserPacket { GameId = presence.GameId, Type = 1 }.Encode();
            await BroadcastInZoneAsync(presence.Space, despawn, presence.GameId, ct);
        }
        finally
        {
            _visibility.Release();
        }
    }

    public IReadOnlyList<ClientSession> GetOnlineSessions() =>
        _visible.Values.Select(p => p.Session).ToArray();

    internal bool IsOnline(ClientSession session, ulong gameId) =>
        _visible.TryGetValue(gameId, out var presence) && presence.Session == session;

    public ClientSession? FindByCharacterName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return _visible.Values.FirstOrDefault()?.Session;

        return _visible.Values.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))?.Session;
    }

    public Task BroadcastAllAsync(byte[] packet, CancellationToken ct) =>
        Task.WhenAll(_visible.Values.Select(p => SendToPresenceAsync(p, packet, ct)));

    internal Task BroadcastInZoneAsync(WorldSpace space, byte[] packet, ulong? excludeGameId, CancellationToken ct) =>
        Task.WhenAll(GetZone(space, excludeGameId).Select(p => SendToPresenceAsync(p, packet, ct)));

    internal Task SendToOnlineAsync(ClientSession session, ulong gameId, byte[] packet, CancellationToken ct, bool quiet = false) =>
        _visible.TryGetValue(gameId, out var presence) && presence.Session == session
            ? SendToPresenceAsync(presence, packet, ct, quiet)
            : Task.CompletedTask;

    internal Presence? FindPresence(ulong gameId) => _visible.GetValueOrDefault(gameId);

    internal Presence[] GetZone(WorldSpace space, ulong? excludeGameId = null) =>
        _visible.Values.Where(p => p.Space == space && p.GameId != excludeGameId).ToArray();

    internal async Task SendToPresenceAsync(Presence presence, byte[] packet, CancellationToken ct, bool quiet = false)
    {
        try
        {
            await presence.Session.SendPacketAsync(packet, ct, quiet,
                () => _visible.TryGetValue(presence.GameId, out var current) && ReferenceEquals(current, presence));
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // The peer disconnected or timed out independently of the sender.
        }
    }
}
