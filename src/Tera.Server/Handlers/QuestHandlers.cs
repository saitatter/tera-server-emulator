// SPDX-License-Identifier: AGPL-3.0-only

using Tera.DataCenter;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed class QuestHandlers
{
    private readonly WorldHandlers _worldHandlers;
    private readonly GameDataCatalog _catalog;

    public QuestHandlers(WorldHandlers worldHandlers, GameDataCatalog catalog)
    {
        _worldHandlers = worldHandlers;
        _catalog = catalog;
    }

    [PacketHandler(GameOpcode.C_NPC_CONTACT)]
    public async Task OnNpcContact(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CNpcContactPacket.Decode(packet);
        if (!_worldHandlers.TryGetSpawnedNpc(req.GameId, out var npc) || npc is null)
        {
            Console.WriteLine($"[Session {session.SessionId}] NPC contact for unknown gameId=0x{req.GameId:X}");
            return;
        }

        var quests = _catalog.GetQuestsForNpc(npc.HuntingZoneId, npc.TemplateId);
        Console.WriteLine($"[Session {session.SessionId}] Contacted NPC '{npc.Name}' (hz={npc.HuntingZoneId}, tid={npc.TemplateId}, quests={quests.Count})");

        var buttons = new List<DialogButtonEntry>();
        uint idx = 1;
        foreach (int qid in quests.Take(5))
        {
            buttons.Add(new DialogButtonEntry { Id = idx++, Icon = 2, Type = 2, Text = $"Quest #{qid}" });
        }
        buttons.Add(new DialogButtonEntry { Id = idx, Icon = 1, Type = 1, Text = "Goodbye" });

        await session.SendPacketAsync(new SDialogPacket
        {
            Buttons = buttons,
            Npc = req.GameId,
            Id = 1,
            DialogType = 1,
            QuestId = quests.Count > 0 ? (uint)quests[0] : 0u,
            CanClose = true
        }.Encode(), ct);
    }

    [PacketHandler(GameOpcode.C_DIALOG)]
    public Task OnDialogSelect(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CDialogPacket.Decode(packet);
        Console.WriteLine($"[Session {session.SessionId}] Dialog choice id={req.Id}, index={req.Index}");
        return session.SendPacketAsync(new SDialogClosePacket { Target = session.GameId, Type = 0 }.Encode(), ct);
    }

    [PacketHandler(GameOpcode.C_DIALOG_CLOSE)]
    public Task OnDialogClose(ClientSession session, byte[] packet, CancellationToken ct) =>
        session.SendPacketAsync(new SDialogClosePacket { Target = session.GameId, Type = 0 }.Encode(), ct);
}
