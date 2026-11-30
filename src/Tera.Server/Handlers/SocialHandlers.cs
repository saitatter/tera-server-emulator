// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed class SocialHandlers
{
    private readonly WorldManager _world;

    public SocialHandlers(WorldManager world)
    {
        _world = world;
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
        await session.SendPacketAsync(new SPlayerStatUpdatePacket
        {
            Level = (short)session.ActiveCharacter.Level,
            Hp = 5000,
            MaxHp = 5000,
            Mp = 2000,
            MaxMp = 2000
        }.Encode(), ct);
    }
}
