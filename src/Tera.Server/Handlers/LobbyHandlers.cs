// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Protocol.Packets;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed class LobbyHandlers
{
    private readonly ICharacterStore _characters;
    private readonly WorldManager _world;
    private readonly IInventoryStore _inventory;
    private readonly IQuestStore? _quests;
    private readonly GameDataCatalog _catalog;
    private readonly bool _seedStarterEquipment;

    public LobbyHandlers(
        ICharacterStore characters,
        WorldManager world,
        IInventoryStore inventory,
        bool seedStarterEquipment = false,
        IQuestStore? quests = null,
        GameDataCatalog? catalog = null)
    {
        _characters = characters;
        _world = world;
        _inventory = inventory;
        _seedStarterEquipment = seedStarterEquipment;
        _quests = quests;
        _catalog = catalog ?? GameDataCatalog.Empty;
    }

    [PacketHandler(GameOpcode.C_GET_USER_LIST)]
    public async Task OnGetUserList(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var stored = _characters.GetByAccount(session.AccountName);
        var entries = stored.Select(c =>
        {
            var equippedItems = _inventory.GetByCharacter(c.Id, SqliteInventoryStore.ContainerEquipment);
            var appearance = CharacterAppearance.FromItems(equippedItems);

            float itemLevel = InventoryHandlers.ComputeEquipmentItemLevel(_catalog, equippedItems);
            int achievementPoints = ComputeAchievementPoints(c.Id);
            long lastLogout = c.LastLogoutTime > 0 ? c.LastLogoutTime : c.CreatedAtUnix;

            return new LobbyCharacterEntry
            {
                Id = c.Id,
                Name = c.Name,
                Gender = c.Gender,
                Race = c.Race,
                Class = c.Class,
                Appearance = c.Appearance,
                Details = c.Details,
                Shape = c.Shape,
                Appearance2 = c.Appearance2,
                Level = c.Level,
                Hp = c.Hp,
                Mp = c.Mp,
                WorldId = c.WorldId,
                GuardId = c.GuardId,
                SectionId = c.SectionId,
                LastLogoutTime = lastLogout,
                LobbySlot = c.LobbySlot,
                AchievementPoints = achievementPoints,
                Laurel = achievementPoints > 0 ? 0 : -1,
                ItemLevel = itemLevel,
                AdventureCoins = 1000,
                AdventureCoinsMax = 1000,
                WeaponEnchant = appearance.WeaponEnchant,
                EquippedItems = appearance.Equipped
            };
        }).ToList();

        Console.WriteLine($"[Session {session.SessionId}] Sending {entries.Count} character(s) for account '{session.AccountName}'.");
        await session.SendPacketAsync(new SGetUserListPacket(entries, session.Config.MaxCharactersPerAccount).Encode((ushort)GameOpcode.S_GET_USER_LIST), ct);
    }

    private int ComputeAchievementPoints(int characterId)
    {
        if (_quests is null)
            return 0;
        int completedQuests = _quests.GetByCharacter(characterId, includeCompleted: true).Count(q => q.Completed);
        return completedQuests * 15;
    }

    [PacketHandler(GameOpcode.C_CAN_CREATE_USER)]
    public Task OnCanCreateUser(ClientSession session, byte[] packet, CancellationToken ct)
    {
        bool canCreate = _characters.GetByAccount(session.AccountName).Count < session.Config.MaxCharactersPerAccount;
        return session.SendPacketAsync(new SCanCreateUserPacket(canCreate).Encode((ushort)GameOpcode.S_CAN_CREATE_USER), ct);
    }

    [PacketHandler(GameOpcode.C_STR_EVALUATE_LIST)]
    public Task OnStrEvaluateList(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CStrEvaluateListPacket.Decode(packet);
        uint result = string.IsNullOrWhiteSpace(req.Name) || req.Name.Length < 2 || req.Name.Length > 16 ? 1u : 0u;
        return session.SendPacketAsync(new SStrEvaluateListPacket(req.Name, req.Type, result).Encode((ushort)GameOpcode.S_STR_EVALUATE_LIST), ct);
    }

    [PacketHandler(GameOpcode.C_CHECK_USERNAME)]
    public Task OnCheckUserName(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CCheckUserNamePacket.Decode(packet);
        bool ok = !string.IsNullOrWhiteSpace(req.Name) && !_characters.IsNameTaken(req.Name);
        Console.WriteLine($"[Session {session.SessionId}] Check username '{req.Name}' -> ok={ok}");
        return session.SendPacketAsync(new SCheckUserNamePacket(ok).Encode((ushort)GameOpcode.S_CHECK_USERNAME), ct);
    }

    [PacketHandler(GameOpcode.C_CREATE_USER)]
    public Task OnCreateUser(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CCreateUserPacket.Decode(packet);
        if (string.IsNullOrWhiteSpace(req.Name) || req.Name.Length is < 2 or > 16)
        {
            Console.WriteLine($"[Session {session.SessionId}] Create character '{req.Name}' rejected.");
            return session.SendPacketAsync(new SCreateUserPacket(false).Encode((ushort)GameOpcode.S_CREATE_USER), ct);
        }

        int? newId = _characters.TryCreate(new CharacterRecord
        {
            AccountName = session.AccountName,
            Name = req.Name,
            Gender = req.Gender,
            Race = req.Race,
            Class = req.Class,
            Appearance = req.Appearance,
            Details = req.Details,
            Shape = req.Shape,
            Appearance2 = req.Appearance2
        }, session.Config.MaxCharactersPerAccount);

        if (newId is null)
            return session.SendPacketAsync(new SCreateUserPacket(false).Encode((ushort)GameOpcode.S_CREATE_USER), ct);

        Console.WriteLine($"[Session {session.SessionId}] Created character id={newId} name='{req.Name}' (race={req.Race}, gender={req.Gender}, class={req.Class}).");
        return session.SendPacketAsync(new SCreateUserPacket(true).Encode((ushort)GameOpcode.S_CREATE_USER), ct);
    }

    [PacketHandler(GameOpcode.C_DELETE_USER)]
    public Task OnDeleteUser(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CDeleteUserPacket.Decode(packet);
        bool deleted = false;
        ulong gameId = ClientSession.CharacterGameId(req.CharacterId);
        if (_world.TryReserve(gameId, session))
        {
            try
            {
                deleted = _characters.Delete(req.CharacterId, session.AccountName);
            }
            finally
            {
                _world.Release(gameId, session);
            }
        }
        return session.SendPacketAsync(new SDeleteUserPacket(deleted).Encode((ushort)GameOpcode.S_DELETE_USER), ct);
    }

    [PacketHandler(GameOpcode.C_CHANGE_USER_LOBBY_SLOT_ID)]
    public Task OnChangeLobbySlot(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CChangeUserLobbySlotIdPacket.Decode(packet);
        _characters.UpdateLobbySlots(session.AccountName, req.Positions);
        return Task.CompletedTask;
    }

    [PacketHandler(GameOpcode.C_SELECT_USER)]
    public async Task OnSelectUser(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CSelectUserPacket.Decode(packet);
        var character = session.TrySelectCharacter(req.CharacterId);
        if (character is null)
            return;

        Console.WriteLine($"[Session {session.SessionId}] Entering world as '{character.Name}' (id={character.Id}, template={session.TemplateId}, zone={session.CurrentZoneId}, pos=({session.X:F1},{session.Y:F1},{session.Z:F1}))");

        if (_seedStarterEquipment)
            _inventory.EnsureStarterEquipment(character.Id, character.Class);

        var appearance = CharacterAppearance.Load(_inventory, character.Id);
        await session.SendPacketAsync(new SSelectUserPacket().Encode((ushort)GameOpcode.S_SELECT_USER), ct);
        await session.SendPacketAsync(new SLoginPacket
        {
            GameId = session.GameId,
            ServerId = 2800,
            DbId = character.Id,
            Name = character.Name,
            TemplateId = session.TemplateId,
            Appearance = character.Appearance,
            Details = character.Details,
            Shape = character.Shape,
            Appearance2 = character.Appearance2,
            Alive = session.Alive,
            Exp = session.Exp,
            NextLevelExp = session.Player.ExperienceThreshold(session.Level),
            WeaponEnchant = appearance.WeaponEnchant,
            EquippedItems = appearance.Equipped,
            Level = (short)character.Level
        }.Encode((ushort)GameOpcode.S_LOGIN), ct);

        await session.SendPacketAsync(new SLoadTopoPacket(session.CurrentZoneId, session.X, session.Y, session.Z).Encode((ushort)GameOpcode.S_LOAD_TOPO), ct);
    }

    [PacketHandler(GameOpcode.C_RETURN_TO_LOBBY, Phase = SessionPhase.LoadingWorld | SessionPhase.InWorld)]
    public async Task OnReturnToLobby(ClientSession session, byte[] packet, CancellationToken ct)
    {
        await session.SendPacketAsync(new SPrepareReturnToLobbyPacket { Time = 0 }.Encode(), ct);
        await session.SaveAndLeaveWorldAsync();
        await session.SendPacketAsync(new SReturnToLobbyPacket().Encode((ushort)GameOpcode.S_RETURN_TO_LOBBY), ct);
    }

    [PacketHandler(GameOpcode.C_CANCEL_RETURN_TO_LOBBY, Phase = SessionPhase.LoadingWorld | SessionPhase.InWorld)]
    public Task OnCancelReturnToLobby(ClientSession session, byte[] packet, CancellationToken ct) =>
        session.SendPacketAsync(new SCancelReturnToLobbyPacket().Encode(), ct);

    [PacketHandler(GameOpcode.C_EXIT, Phase = SessionPhase.Any)]
    public async Task OnExit(ClientSession session, byte[] packet, CancellationToken ct)
    {
        await session.SendPacketAsync(new SPrepareExitPacket { Countdown = 0 }.Encode(), ct);
        if (session.ActiveCharacter is not null)
            await session.SaveAndLeaveWorldAsync();
        await session.SendPacketAsync(new SExitPacket { Category = 0, Code = 0 }.Encode(), ct);
    }

    [PacketHandler(GameOpcode.C_CANCEL_EXIT, Phase = SessionPhase.Any)]
    public Task OnCancelExit(ClientSession session, byte[] packet, CancellationToken ct) =>
        session.SendPacketAsync(new SCancelExitPacket().Encode(), ct);
}
