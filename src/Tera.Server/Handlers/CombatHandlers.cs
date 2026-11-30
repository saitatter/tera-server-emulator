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
    public Task OnStartSkill(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CStartSkillPacket.Decode(packet);
        return PlaySkillActionAsync(session, req.SkillId, req.X, req.Y, req.Z, req.Heading, req.Moving, req.DestX, req.DestY, req.DestZ, req.Target, ct);
    }

    [PacketHandler(GameOpcode.C_START_INSTANCE_SKILL)]
    public Task OnStartInstanceSkill(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CStartInstanceSkillPacket.Decode(packet);
        return PlaySkillActionAsync(session, req.SkillId, req.X, req.Y, req.Z, req.Heading, moving: false, req.X, req.Y, req.Z, target: 0, ct);
    }

    [PacketHandler(GameOpcode.C_CANCEL_SKILL)]
    public Task OnCancelSkill(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return Task.CompletedTask;

        var req = CCancelSkillPacket.Decode(packet);
        byte[] end = new SActionEndPacket
        {
            GameId = session.GameId,
            X = session.X,
            Y = session.Y,
            Z = session.Z,
            Heading = session.Heading,
            TemplateId = session.TemplateId,
            SkillId = req.SkillId,
            Type = req.Type,
            ActionId = _nextActionId
        }.Encode();
        return _world.BroadcastInZoneAsync(session.CurrentZoneId, end, excludeGameId: null, ct);
    }

    private async Task PlaySkillActionAsync(
        ClientSession session,
        ulong skillId,
        float x, float y, float z,
        short heading,
        bool moving,
        float destX, float destY, float destZ,
        ulong target,
        CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        Console.WriteLine($"[Session {session.SessionId}] Cast skill 0x{skillId:X} (id={skillId & 0xFFFFFF}) at ({x:F1}, {y:F1}, {z:F1})");

        uint actionId = Interlocked.Increment(ref _nextActionId);
        session.UpdatePosition(x, y, z, heading);

        byte[] stage = new SActionStagePacket
        {
            GameId = session.GameId,
            X = x,
            Y = y,
            Z = z,
            Heading = heading,
            TemplateId = session.TemplateId,
            SkillId = skillId,
            Stage = 0,
            Speed = 1.0f,
            ProjectileSpeed = 1.0f,
            ActionId = actionId,
            EffectScale = 1.0f,
            Moving = moving,
            DestX = destX,
            DestY = destY,
            DestZ = destZ,
            Target = target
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
                    SkillId = skillId,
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
