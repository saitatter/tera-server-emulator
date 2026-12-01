// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Tera.DataCenter;
using Tera.Database;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

internal sealed class ClientServiceHandlers(GameDataCatalog catalog, IQuestStore quests)
{
    private const int PartyInviteType = 4;
    private const int InGameShopType = 63;
    private const int StyleShopType = 77;
    private int _nextShopContract;
    private WorldManager? _world;
    private SocialHandlers? _social;
    private readonly ConcurrentDictionary<int, (ClientSession Sender, ClientSession Recipient, long ExpiresAtTick)> _pendingPartyInvites = new();

    internal void AttachSocial(WorldManager world, SocialHandlers social)
    {
        _world = world;
        _social = social;
    }

    [PacketHandler(GameOpcode.C_REQUEST_ACHIEVEMENT_LIST)]
    public Task OnRequestAchievements(ClientSession session, byte[] packet, CancellationToken ct) =>
        SendAchievementsAsync(session, ct);

    public Task SendAchievementsAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return Task.CompletedTask;
        var eligible = catalog.GetAchievements(character.Class).ToArray();
        var completedQuests = quests.GetCompletionTimes(character.Id);
        var completed = eligible.Where(achievement => completedQuests.ContainsKey(achievement.QuestId))
            .Select(achievement => new AchievementCompletion
            {
                Id = (uint)achievement.Id, CompletionTime = (ulong)completedQuests[achievement.QuestId]
            }).ToArray();
        return session.SendPacketAsync(new SLoadAchievementListPacket
        {
            GameId = session.GameId,
            Possible = (uint)eligible.Length,
            Accomplished = (uint)completed.Length,
            Achievements = completed
        }.Encode(), ct);
    }

    [PacketHandler(GameOpcode.C_EVENT_GUIDE)]
    public Task OnEventGuide(ClientSession session, byte[] packet, CancellationToken ct)
    {
        DateTime utc = DateTime.UtcNow;
        DateTime first = new(utc.Year, utc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime week = first.AddDays(-(((int)first.DayOfWeek + 6) % 7));
        var weeks = new List<AttendanceWeek>();
        while (week < first.AddMonths(1))
        {
            weeks.Add(new AttendanceWeek
            {
                Time = new DateTimeOffset(week).ToUnixTimeSeconds(),
                Days = Enumerable.Range(0, 7).Select(_ => new AttendanceDay()).ToArray()
            });
            week = week.AddDays(7);
        }
        return session.SendPacketAsync(new SEventGuidePacket { Weeks = weeks }.Encode(), ct);
    }

    [PacketHandler(GameOpcode.C_REQUEST_COUPON_LIST)]
    public Task OnCouponList(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var request = CRequestCouponListPacket.Decode(packet);
        return session.SendPacketAsync(new SCouponListPacket { Page = Math.Max(0, request.Page) }.Encode(), ct);
    }

    [PacketHandler(GameOpcode.C_REQUEST_RIGHT_ITEM_LIST)]
    public Task OnRightItems(ClientSession session, byte[] packet, CancellationToken ct) =>
        session.SendPacketAsync(new SRightItemListPacket().Encode(), ct);

    [PacketHandler(GameOpcode.C_SHOW_AWESOMIUMWEB_SHOP)]
    public Task OnOpenShop(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (!session.IsLoopback)
            return session.SendSystemChatAsync("The offline shop page is available on the server host.", ct);

        string link = session.ActiveCharacter is { } character
            ? $"{GmBridgeServer.Prefix}shop?player={Uri.EscapeDataString(character.Name)}"
            : $"{GmBridgeServer.Prefix}shop";
        return session.SendPacketAsync(new SShowAwesomiumwebShopPacket { Link = link }.Encode(), ct);
    }

    [PacketHandler(GameOpcode.C_REQUEST_INGAMESTORE_PRODUCT_LIST)]
    public Task OnRequestShopProducts(ClientSession session, byte[] packet, CancellationToken ct) =>
        SendShopProductsAsync(session, ct);

    [PacketHandler(GameOpcode.C_REQUEST_CONTRACT)]
    public async Task OnRequestContract(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (packet.Length < 34 || !session.Alive || session.ActiveCharacter is null)
            return;

        var reader = new PacketReader(packet) { Position = 12 };
        int nameOffset = reader.ReadUInt16();
        int dataOffset = reader.ReadUInt16();
        int dataLength = reader.ReadUInt16();
        int type = reader.ReadInt32();
        Console.WriteLine($"[Session {session.SessionId}] Requested contract type {type}.");
        if (type == PartyInviteType)
        {
            await HandlePartyInviteContractAsync(session, packet, nameOffset, ct);
            return;
        }
        if (type is not (InGameShopType or StyleShopType))
            return;

        byte[] data = [];
        if (type == StyleShopType)
        {
            // The client expects a four-byte promotion status. Zero selects the standard preview.
            data = new byte[4];
        }
        else if (dataLength != 0)
        {
            if (dataLength > 1024 || dataOffset < 34 || dataOffset + dataLength > packet.Length)
                return;
            data = packet.AsSpan(dataOffset, dataLength).ToArray();
        }

        await OpenShopContractAsync(session, type, data, ct);
    }

    private async Task HandlePartyInviteContractAsync(ClientSession sender, byte[] packet, int nameOffset, CancellationToken ct)
    {
        if (_world is null || sender.ActiveCharacter is not { } senderChar || nameOffset < 24 || nameOffset >= packet.Length)
            return;

        var nameReader = new PacketReader(packet);
        string targetName = nameReader.ReadUtf16StringAt((ushort)nameOffset).Trim();
        if (string.IsNullOrEmpty(targetName))
            return;

        Console.WriteLine($"[Party] Invite contract from '{senderChar.Name}' to '{targetName}'.");
        var recipient = _world.FindByCharacterName(targetName);
        if (recipient is null || recipient.ActiveCharacter is not { } recipientChar || recipient.GameId == sender.GameId)
        {
            await sender.SendSystemChatAsync($"[Party] Player '{targetName}' is not online.", ct);
            return;
        }

        if (_social?.IsBlockedBy(recipient, senderChar.Name) == true)
        {
            await sender.SendSystemChatAsync($"[Party] Player '{recipientChar.Name}' is not accepting invitations from you.", ct);
            return;
        }

        PruneExpiredPartyInvites();
        int contractId = Interlocked.Increment(ref _nextShopContract);
        _pendingPartyInvites[contractId] = (sender, recipient, Environment.TickCount64 + 30_000L);
        byte[] requestPkt = new SRequestContractPacket
        {
            SenderId = sender.GameId,
            RecipientId = recipient.GameId,
            Type = PartyInviteType,
            Id = contractId,
            ServerId = 2800,
            SenderName = senderChar.Name,
            RecipientName = recipientChar.Name,
            Data = new byte[4],
            Time = 30
        }.Encode();
        await sender.SendPacketAsync(new SReplyRequestContractPacket { Type = PartyInviteType }.Encode(), ct);
        await sender.SendPacketAsync(requestPkt, ct);
        await recipient.SendPacketAsync(requestPkt, ct);
        await recipient.SendPacketAsync(new SBeginThroughArbiterContractPacket
        {
            SenderName = senderChar.Name,
            Data = new byte[4],
            ServerId = 2800,
            Type = PartyInviteType,
            Id = (uint)contractId,
            ArbiterId = (uint)contractId
        }.Encode(), ct);
    }

    [PacketHandler(GameOpcode.C_REPLY_THROUGH_ARBITER_CONTRACT)]
    public async Task OnReplyThroughArbiterContract(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (packet.Length < 22)
            return;

        // C_REPLY_THROUGH_ARBITER_CONTRACT.1.def:
        // [4..5] ushort off_recipient, [6..9] uint32 type, [10..17] uint64 id, [18..21] uint32 response
        // Also support an optional 8-byte client prefix (+12/+14/+18/+26).
        uint type = 0;
        ulong rawId = 0;
        uint response = 0;

        var reader = new PacketReader(packet);
        ushort off1 = reader.ReadUInt16();
        uint type1 = reader.ReadUInt32();
        ulong id1 = reader.ReadUInt64();
        uint resp1 = reader.ReadUInt32();

        if (type1 == PartyInviteType && off1 >= 22 && off1 <= packet.Length)
        {
            type = type1;
            rawId = id1;
            response = resp1;
        }
        else if (packet.Length >= 30)
        {
            var prefixed = new PacketReader(packet) { Position = 12 };
            ushort off2 = prefixed.ReadUInt16();
            uint type2 = prefixed.ReadUInt32();
            ulong id2 = prefixed.ReadUInt64();
            uint resp2 = prefixed.ReadUInt32();
            if (type2 == PartyInviteType && off2 >= 22 && off2 <= packet.Length)
            {
                type = type2;
                rawId = id2;
                response = resp2;
            }
        }

        Console.WriteLine($"[Session {session.SessionId}] C_REPLY_THROUGH_ARBITER_CONTRACT len={packet.Length} type={type} id={rawId} response={response}");
        if (type != PartyInviteType)
            return;

        int contractId = (int)rawId;
        bool accept = response != 0;

        if (!_pendingPartyInvites.TryRemove(contractId, out var invite))
        {
            // Fallback: match the latest pending invite targeting this session
            var fallback = _pendingPartyInvites.FirstOrDefault(kv => kv.Value.Recipient.GameId == session.GameId);
            if (fallback.Key == 0 || !_pendingPartyInvites.TryRemove(fallback.Key, out invite))
                return;
            contractId = fallback.Key;
        }

        await invite.Recipient.SendPacketAsync(new SEndThroughArbiterContractPacket
        {
            Type = PartyInviteType,
            Id = (uint)contractId,
            Success = accept
        }.Encode(), ct);

        if (accept && Environment.TickCount64 <= invite.ExpiresAtTick
            && invite.Recipient.GameId == session.GameId
            && _social is not null && invite.Recipient.ActiveCharacter is { } recipientChar)
        {
            var acceptWriter = new PacketWriter((ushort)GameOpcode.S_ACCEPT_CONTRACT, 16);
            acceptWriter.WriteInt32(PartyInviteType);
            acceptWriter.WriteInt32(contractId);
            byte[] acceptedPkt = acceptWriter.ToArray();
            await invite.Sender.SendPacketAsync(acceptedPkt, ct);
            await invite.Recipient.SendPacketAsync(acceptedPkt, ct);
            await _social.InviteToPartyAsync(invite.Sender, recipientChar.Name, ct);
        }
        else
        {
            await SendPartyCancelAsync(invite.Sender, invite.Recipient, contractId, ct);
        }
    }

    [PacketHandler(GameOpcode.C_ACCEPT_CONTRACT)]
    public async Task OnAcceptContract(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (packet.Length < 12)
            return;
        int type, id;
        if (packet.Length >= 20)
        {
            var reader = new PacketReader(packet) { Position = 12 };
            type = reader.ReadInt32();
            id = reader.ReadInt32();
        }
        else
        {
            var req = CAcceptContractPacket.Decode(packet);
            type = req.Type;
            id = req.Id;
        }
        if (type != PartyInviteType || !_pendingPartyInvites.TryRemove(id, out var invite))
            return;
        if (Environment.TickCount64 > invite.ExpiresAtTick)
        {
            await SendPartyCancelAsync(invite.Sender, invite.Recipient, id, ct);
            return;
        }
        if (invite.Recipient.GameId != session.GameId || _social is null || invite.Recipient.ActiveCharacter is not { } recipientChar)
            return;

        await _social.InviteToPartyAsync(invite.Sender, recipientChar.Name, ct);
    }

    [PacketHandler(GameOpcode.C_REJECT_CONTRACT)]
    public async Task OnRejectContract(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (packet.Length < 12)
            return;
        int type, id;
        if (packet.Length >= 20)
        {
            var reader = new PacketReader(packet) { Position = 12 };
            type = reader.ReadInt32();
            id = reader.ReadInt32();
        }
        else
        {
            var req = CRejectContractPacket.Decode(packet);
            type = req.Type;
            id = req.Id;
        }
        if (type != PartyInviteType || !_pendingPartyInvites.TryRemove(id, out var invite))
            return;

        await SendPartyCancelAsync(invite.Sender, invite.Recipient, id, ct);
    }

    internal async Task CancelPendingInvitesAsync(ClientSession departing, CancellationToken ct)
    {
        foreach (var (id, invite) in _pendingPartyInvites)
        {
            if (invite.Sender == departing || invite.Recipient == departing)
            {
                if (_pendingPartyInvites.TryRemove(id, out var removed))
                    await SendPartyCancelAsync(removed.Sender, removed.Recipient, id, ct);
            }
        }
    }

    private void PruneExpiredPartyInvites()
    {
        long now = Environment.TickCount64;
        foreach (var (id, invite) in _pendingPartyInvites)
        {
            if (now > invite.ExpiresAtTick)
                _pendingPartyInvites.TryRemove(id, out _);
        }
    }

    private async Task SendPartyCancelAsync(ClientSession sender, ClientSession recipient, int contractId, CancellationToken ct)
    {
        byte[] cancelPkt = new SCancelContractPacket
        {
            SenderId = sender.GameId,
            RecipientId = recipient.GameId,
            Type = PartyInviteType,
            Id = contractId
        }.Encode();
        if (_world is not null)
        {
            await _world.SendToOnlineAsync(sender, sender.GameId, cancelPkt, ct);
            await _world.SendToOnlineAsync(recipient, recipient.GameId, cancelPkt, ct);
        }
    }

    public Task<bool> OpenStyleShopAsync(ClientSession session, CancellationToken ct) =>
        OpenShopContractAsync(session, StyleShopType, new byte[4], ct);

    public Task<bool> OpenNativeShopAsync(ClientSession session, CancellationToken ct) =>
        OpenShopContractAsync(session, InGameShopType, [], ct);

    private async Task<bool> OpenShopContractAsync(ClientSession session, int type, byte[] data, CancellationToken ct)
    {
        if (!session.Alive || session.ActiveCharacter is not { } character)
            return false;

        if (session.ShopContract is { } previous)
            await CloseShopContractAsync(session, previous.Type, previous.Id, ct);

        int id = Interlocked.Increment(ref _nextShopContract);
        session.ShopContract = (type, id);
        await session.SendPacketAsync(new SRequestContractPacket
        {
            SenderId = session.GameId,
            SenderName = character.Name,
            Type = type,
            Id = id,
            Data = data
        }.Encode(), ct);
        if (type == InGameShopType)
            await SendShopProductsAsync(session, ct);
        else
            await session.SendPacketAsync(new SRequestStyleShopMarkProductlistPacket().Encode(), ct);

        return true;
    }

    [PacketHandler(GameOpcode.C_CANCEL_CONTRACT)]
    public Task OnCancelContract(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (packet.Length != 20)
            return Task.CompletedTask;
        var request = CCancelContractPacket.Decode(packet);
        if (request.Type == PartyInviteType
            && _pendingPartyInvites.TryGetValue(request.Id, out var invite)
            && (invite.Sender == session || invite.Recipient == session)
            && _pendingPartyInvites.TryRemove(request.Id, out var removed))
        {
            return SendPartyCancelAsync(removed.Sender, removed.Recipient, request.Id, ct);
        }

        return session.ShopContract == (request.Type, request.Id)
            ? CloseShopContractAsync(session, request.Type, request.Id, ct)
            : Task.CompletedTask;
    }

    private static Task CloseShopContractAsync(ClientSession session, int type, int id, CancellationToken ct)
    {
        session.ShopContract = null;
        return session.SendPacketAsync(new SCancelContractPacket
        {
            SenderId = session.GameId,
            Type = type,
            Id = id
        }.Encode(), ct);
    }

    private static async Task SendShopProductsAsync(ClientSession session, CancellationToken ct)
    {
        await session.SendPacketAsync(new SIngameshopCategoryBeginPacket().Encode(), ct);
        await session.SendPacketAsync(new SIngameshopCategoryEndPacket().Encode(), ct);
        await session.SendPacketAsync(new SIngameshopProductBeginPacket().Encode(), ct);
        await session.SendPacketAsync(new SIngameshopProductEndPacket().Encode(), ct);
    }
}
