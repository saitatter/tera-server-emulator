// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Protocol.Packets;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed class SystemHandlers
{
    [PacketHandler(GameOpcode.C_CHECK_VERSION)]
    public async Task OnCheckVersion(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CCheckVersionPacket.Decode(packet);
        string versions = string.Join(", ", req.Versions.Select(v => $"[{v.Index}]={v.Value}"));
        Console.WriteLine($"[Session {session.SessionId}] Client versions: {versions}");
        await session.SendPacketAsync(new SCheckVersionPacket(true).Encode((ushort)GameOpcode.S_CHECK_VERSION), ct);
    }

    [PacketHandler(GameOpcode.C_LOGIN_ARBITER, Phase = SessionPhase.Connecting)]
    public async Task OnLoginArbiter(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var login = CLoginArbiterPacket.Decode(packet);
        session.EnterLobby(string.IsNullOrWhiteSpace(login.AccountName) ? "dev" : login.AccountName);
        Console.WriteLine($"[Session {session.SessionId}] Login request: account='{session.AccountName}', patch={login.PatchVersion}, lang={login.Language}, ticketLen={login.Ticket.Length}");

        await session.SendPacketAsync(new SLoadingScreenControlInfoPacket(false).Encode((ushort)GameOpcode.S_LOADING_SCREEN_CONTROL_INFO), ct);
        await session.SendPacketAsync(new SRemainPlayTimePacket().Encode((ushort)GameOpcode.S_REMAIN_PLAY_TIME), ct);
        await session.SendPacketAsync(new SLoginArbiterPacket(true).Encode((ushort)GameOpcode.S_LOGIN_ARBITER), ct);
        await session.SendPacketAsync(new SLoginAccountInfoPacket(session.Config.ServerName, 1).Encode((ushort)GameOpcode.S_LOGIN_ACCOUNT_INFO), ct);
    }

    [PacketHandler(GameOpcode.C_SERVER_TIME)]
    public Task OnServerTime(ClientSession session, byte[] packet, CancellationToken ct) =>
        session.SendPacketAsync(new SServerTimePacket { Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }.Encode(), ct);

    [PacketHandler(GameOpcode.C_GUARD_PK_POLICY)]
    public Task OnGuardPkPolicy(ClientSession session, byte[] packet, CancellationToken ct) =>
        session.SendPacketAsync(new SGuardPkPolicyPacket { CanCombat = false }.Encode(), ct);

    [PacketHandler(GameOpcode.C_REQUEST_GAMESTAT_PING, quiet: true)]
    public Task OnPing(ClientSession session, byte[] packet, CancellationToken ct) =>
        session.SendPacketAsync(new SResponseGamestatPongPacket().Encode((ushort)GameOpcode.S_RESPONSE_GAMESTAT_PONG), ct, quiet: true);

    [PacketHandler(GameOpcode.C_SIMPLE_TIP_REPEAT_CHECK, quiet: true)]
    public Task OnSimpleTip(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CSimpleTipRepeatCheckPacket.Decode(packet);
        return session.SendPacketAsync(new SSimpleTipRepeatCheckPacket(req.TipId, false).Encode((ushort)GameOpcode.S_SIMPLE_TIP_REPEAT_CHECK), ct, quiet: true);
    }

    [PacketHandler(GameOpcode.C_SET_VISIBLE_RANGE, quiet: true)]
    [PacketHandler(GameOpcode.C_HARDWARE_INFO, quiet: true)]
    [PacketHandler(GameOpcode.C_LOAD_TOPO_PROGRESS, quiet: true)]
    [PacketHandler(GameOpcode.C_VISIT_NEW_SECTION, quiet: true)]
    [PacketHandler(GameOpcode.C_CLIENT_LOG, quiet: true)]
    [PacketHandler(GameOpcode.C_UPDATE_CONTENTS_PLAYTIME, quiet: true)]
    [PacketHandler(GameOpcode.C_LOAD_BATTLE_PASS_INFO, quiet: true)]
    [PacketHandler(GameOpcode.C_AVAILABLE_EVENT_MATCHING_LIST, quiet: true)]
    [PacketHandler(GameOpcode.C_REQUEST_SERVANT_INFO_LIST, quiet: true)]
    [PacketHandler(GameOpcode.C_REQUEST_SERVANT_ADVENTURE_LIST, quiet: true)]
    [PacketHandler(GameOpcode.C_REQUEST_GUILD_PERK_LIST, quiet: true)]
    [PacketHandler(GameOpcode.C_REQUEST_INGAMESTORE_PRODUCT_LIST, quiet: true)]
    [PacketHandler(GameOpcode.C_EVENT_GUIDE, quiet: true)]
    [PacketHandler(GameOpcode.C_TRADE_BROKER_HIGHEST_ITEM_LEVEL, quiet: true)]
    [PacketHandler(GameOpcode.C_RQ_SKILL_POLISHING_EXP_INFO, quiet: true)]
    [PacketHandler(GameOpcode.C_RQ_SKILL_POLISHING_LIST, quiet: true)]
    [PacketHandler(GameOpcode.C_CLASS_ENHANCE_SKILL_LIST, quiet: true)]
    public Task OnIgnoredTelemetry(ClientSession session, byte[] packet, CancellationToken ct) => Task.CompletedTask;
}
