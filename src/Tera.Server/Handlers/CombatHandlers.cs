// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed class CombatHandlers
{
    private readonly WorldManager _world;
    private uint _nextActionId = 1;

    public CombatHandlers(WorldManager world)
    {
        _world = world;
    }

    [PacketHandler(GameOpcode.C_SKILL_LEARN_LIST)]
    public Task OnSkillLearnList(ClientSession session, byte[] packet, CancellationToken ct) =>
        session.SendPacketAsync(new SSkillLearnListPacket().Encode(), ct);

    [PacketHandler(GameOpcode.C_START_SKILL)]
    public async Task OnStartSkill(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        var req = CStartSkillPacket.Decode(packet);
        uint actionId = Interlocked.Increment(ref _nextActionId);
        session.UpdatePosition(req.X, req.Y, req.Z, req.Heading);

        byte[] stage = new SActionStagePacket
        {
            GameId = session.GameId,
            X = req.X,
            Y = req.Y,
            Z = req.Z,
            Heading = req.Heading,
            TemplateId = session.TemplateId,
            SkillId = req.SkillId,
            Stage = 0,
            Speed = 1.0f,
            ProjectileSpeed = 1.0f,
            ActionId = actionId,
            EffectScale = 1.0f,
            Moving = req.Moving,
            DestX = req.DestX,
            DestY = req.DestY,
            DestZ = req.DestZ,
            Target = req.Target
        }.Encode();

        await _world.BroadcastInZoneAsync(session.CurrentZoneId, stage, excludeGameId: null, ct);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(400, ct);
                byte[] end = new SActionEndPacket
                {
                    GameId = session.GameId,
                    X = session.X,
                    Y = session.Y,
                    Z = session.Z,
                    Heading = session.Heading,
                    TemplateId = session.TemplateId,
                    SkillId = req.SkillId,
                    Type = 0,
                    ActionId = actionId
                }.Encode();
                await _world.BroadcastInZoneAsync(session.CurrentZoneId, end, excludeGameId: null, ct);
            }
            catch
            {
                // Session closed during skill animation
            }
        }, ct);
    }
}
