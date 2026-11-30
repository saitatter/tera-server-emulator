// SPDX-License-Identifier: AGPL-3.0-only

using Tera.DataCenter;
using Tera.Database;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

internal sealed class ClientServiceHandlers(GameDataCatalog catalog, IQuestStore quests)
{
    private const int InGameShopType = 63;
    private const int StyleShopType = 77;
    private int _nextShopContract;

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
        if (packet.Length < 34 || !session.Alive || session.ActiveCharacter is not { } character)
            return;

        var reader = new PacketReader(packet) { Position = 14 };
        int dataOffset = reader.ReadUInt16();
        int dataLength = reader.ReadUInt16();
        int type = reader.ReadInt32();
        Console.WriteLine($"[Session {session.SessionId}] Requested contract type {type}.");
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
    }

    public async Task OpenStyleShopAsync(ClientSession session, CancellationToken ct)
    {
        if (!session.Alive || session.ActiveCharacter is not { } character)
            return;

        if (session.ShopContract is { } previous)
            await CloseShopContractAsync(session, previous.Type, previous.Id, ct);

        int id = Interlocked.Increment(ref _nextShopContract);
        session.ShopContract = (StyleShopType, id);
        await session.SendPacketAsync(new SRequestContractPacket
        {
            SenderId = session.GameId,
            SenderName = character.Name,
            Type = StyleShopType,
            Id = id,
            Data = new byte[4]
        }.Encode(), ct);
        await session.SendPacketAsync(new SRequestStyleShopMarkProductlistPacket().Encode(), ct);
    }

    [PacketHandler(GameOpcode.C_CANCEL_CONTRACT)]
    public Task OnCancelContract(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (packet.Length != 12)
            return Task.CompletedTask;
        var request = CCancelContractPacket.Decode(packet);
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
