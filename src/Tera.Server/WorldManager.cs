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
            _visible.TryAdd(presence.GameId, presence);
            session.CompleteWorldLoad();
            await ReconcilePeersAsync(presence, buildSpawn, rebuildReceiver: false, ct);
        }
        finally
        {
            _visibility.Release();
        }
    }

    internal async Task RefreshPeersAsync(ClientSession session, Func<ClientSession, byte[]> buildSpawn,
        bool rebuildReceiver, CancellationToken ct)
    {
        await _visibility.WaitAsync(ct);
        try
        {
            if (FindPresence(session.GameId) is { } presence && presence.Session == session && IsCurrent(presence))
                await ReconcilePeersAsync(presence, buildSpawn, rebuildReceiver, ct);
        }
        finally
        {
            _visibility.Release();
        }
    }

    private async Task ReconcilePeersAsync(Presence viewer, Func<ClientSession, byte[]> buildSpawn,
        bool rebuildReceiver, CancellationToken ct)
    {
        foreach (var peer in GetZone(viewer.Space, viewer.GameId))
        {
            var displayed = viewer.Session.Player.VisiblePeerIds;
            if (rebuildReceiver && displayed.Remove(peer.GameId))
            {
                var despawn = new SDespawnUserPacket { GameId = peer.GameId, Type = 1 };
                await SendToPresenceAsync(viewer, despawn.Encode(), ct, quiet: true);
            }
            await EnsureSpawnAsync(viewer, peer);
            await EnsureSpawnAsync(peer, viewer);
        }

        async Task EnsureSpawnAsync(Presence receiver, Presence actor)
        {
            var displayed = receiver.Session.Player.VisiblePeerIds;
            if (!displayed.Contains(actor.GameId) && IsCurrent(actor)
                && await SendToPresenceAsync(receiver, buildSpawn(actor.Session), ct, quiet: true, source: actor))
            {
                displayed.Add(actor.GameId);
                long now = Environment.TickCount64;
                foreach (var abn in actor.Session.Player.ActiveAbnormalities.Values.ToArray())
                {
                    long remaining = abn.ExpiresAtMs - now;
                    if (remaining <= 0)
                        continue;
                    byte[] abnPkt = new SAbnormalityBeginPacket
                    {
                        Target = actor.GameId,
                        Source = abn.Source,
                        Id = abn.Id,
                        Duration = remaining,
                        Stacks = abn.Stacks
                    }.Encode();
                    await SendToPresenceAsync(receiver, abnPkt, ct, quiet: true, source: actor);
                }
            }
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
            byte[] despawn = new SDespawnUserPacket { GameId = presence.GameId, Type = 1 }.Encode();
            foreach (var peer in GetZone(presence.Space, presence.GameId))
                if (peer.Session.Player.VisiblePeerIds.Remove(presence.GameId))
                    await SendToPresenceAsync(peer, despawn, ct);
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
        _visible.Values.Where(p => p.Space == space && p.GameId != excludeGameId && IsCurrent(p)).ToArray();

    private bool IsCurrent(Presence presence) =>
        presence.Session.Phase == SessionPhase.InWorld && presence.Session.ZoneVisit == presence.ZoneVisit
        && _visible.TryGetValue(presence.GameId, out var current) && ReferenceEquals(current, presence);

    internal async Task<bool> SendToPresenceAsync(Presence presence, byte[] packet, CancellationToken ct,
        bool quiet = false, Presence? source = null)
    {
        try
        {
            return await presence.Session.SendPacketAsync(packet, ct, quiet,
                () => IsCurrent(presence) && (source is null || IsCurrent(source)));
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
