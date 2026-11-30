// SPDX-License-Identifier: AGPL-3.0-only

using Tera.DataCenter;
using Tera.Database;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

internal sealed class ClientServiceHandlers(GameDataCatalog catalog, IQuestStore quests)
{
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
    public Task OnOpenShop(ClientSession session, byte[] packet, CancellationToken ct) =>
        session.IsLoopback
            ? session.SendPacketAsync(new SShowAwesomiumwebShopPacket { Link = GmBridgeServer.Prefix + "shop" }.Encode(), ct)
            : session.SendSystemChatAsync("The offline shop page is available on the server host.", ct);

    [PacketHandler(GameOpcode.C_REQUEST_INGAMESTORE_PRODUCT_LIST)]
    public async Task OnRequestShopProducts(ClientSession session, byte[] packet, CancellationToken ct)
    {
        await session.SendPacketAsync(new SIngameshopCategoryBeginPacket().Encode(), ct);
        await session.SendPacketAsync(new SIngameshopCategoryEndPacket().Encode(), ct);
        await session.SendPacketAsync(new SIngameshopProductBeginPacket().Encode(), ct);
        await session.SendPacketAsync(new SIngameshopProductEndPacket().Encode(), ct);
    }
}
