// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Protocol.Packets;
using Tera.Server.Dispatching;

namespace Tera.Server.Handlers;

public sealed partial class WorldHandlers
{
    private readonly ICharacterStore _characters;
    private readonly WorldManager _world;
    private readonly GameDataCatalog _catalog;
    private readonly ZoneSpatialIndex _spatial;
    private readonly NpcNavigation _navigation;
    private readonly ClientServiceHandlers _services;
    private readonly PartyManager _parties;
    private readonly ICharacterSettingsStore? _settings;
    private readonly WorldHooks _hooks;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, (WorldSpace Space, long ExpiresAtMs)> _activeBonfires = new();
    private long _nextBonfireGameId = 0x0000B000_00000001L;

    internal WorldHandlers(ICharacterStore characters, WorldManager world, GameDataCatalog catalog, ClientServiceHandlers services,
        GameplayRules rules, PartyManager parties, ICharacterSettingsStore? settings = null, WorldHooks? hooks = null)
    {
        _characters = characters;
        _world = world;
        _catalog = catalog;
        _services = services;
        _parties = parties;
        _settings = settings;
        _hooks = hooks ?? new WorldHooks();
        _spatial = new ZoneSpatialIndex(catalog, rules);
        _navigation = new NpcNavigation(rules.NavigationBlockers);
    }

    [PacketHandler(GameOpcode.C_LOAD_TOPO_FIN, Phase = SessionPhase.LoadingWorld)]
    public async Task OnLoadTopoFin(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        Console.WriteLine($"[Session {session.SessionId}] Spawning '{session.ActiveCharacter.Name}' in zone {session.CurrentZoneId} at ({session.X:F1}, {session.Y:F1}, {session.Z:F1})");

        _hooks.SyncEquippedStats?.Invoke(session);
        await session.SendPacketAsync(new SSpawnMePacket(session.GameId, session.X, session.Y, session.Z, session.Heading).Encode((ushort)GameOpcode.S_SPAWN_ME), ct);
        await session.SendPacketAsync(new SCurrentChannelPacket(session.CurrentZoneId).Encode((ushort)GameOpcode.S_CURRENT_CHANNEL), ct);
        var sections = BuildVisitedSections(session.ActiveCharacter);
        await session.SendPacketAsync(new SVisitedSectionListPacket { Sections = sections }.Encode(), ct, quiet: true);
        await session.SendPacketAsync(new SServerTimePacket { Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }.Encode(), ct);
        await session.SendPacketAsync(new SGuardPkPolicyPacket { CanCombat = true }.Encode(), ct);
        await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
        await session.SendPacketAsync(new SPlayerChangeStaminaPacket { Current = session.Player.CurrentStamina, Max = PlayerState.MaxStamina }.Encode(), ct);
        await session.SendPacketAsync(new SPlayerChangeMpPacket { Current = session.CurrentMp, Max = session.MaxMp, Target = session.GameId, Source = session.GameId }.Encode(), ct);

        await SendSkillListAsync(session, ct);
        foreach (var hook in _hooks.OnWorldEntered)
            await hook(session, ct);
        await SendSavedClientSettingsAsync(session, ct);
        await _services.SendAchievementsAsync(session, ct);
        int loadingVisit = session.ZoneVisit;
        if (_hooks.OnWorldQuestsSync is not null)
            await _hooks.OnWorldQuestsSync(session, ct);
        if (session.ZoneVisit != loadingVisit)
            return;

        int spawnedCount = await EnterNpcVisibilityAsync(session, ct);

        Console.WriteLine($"[Session {session.SessionId}] Populated {spawnedCount} official NPC/monster spawn(s) near ({session.X:F0}, {session.Y:F0}) in zone {session.CurrentZoneId}.");

        await session.SendSystemChatAsync($"Welcome to {session.Config.ServerName}! Loaded {session.ActiveCharacter.Name}'s class skills & {spawnedCount} nearby NPCs. Commands: !velika, !mount, !dress, !tikat, !campfire, !pos, !unstuck, !tp, !spawn", ct);
    }

    public Task SendSkillListAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character)
            return Task.CompletedTask;

        // In S_SKILL_LIST.2, Active=true for active skills and Active=false for passive skills.
        var skills = _catalog.GetSkillsForClass(character.Class, session.Level, session.TemplateId, character.Race, character.Gender)
            .Select(s => new SkillListEntry { Id = s.SkillId, Active = s.IsActive })
            .ToList();
        if (_settings is not null)
        {
            var seen = skills.Select(s => s.Id).ToHashSet();
            foreach (uint learned in _settings.GetLearnedSkills(character.Id))
            {
                if (seen.Add(learned))
                    skills.Add(new SkillListEntry { Id = learned, Active = true });
            }
        }
        return session.SendPacketAsync(new SSkillListPacket { Skills = skills }.Encode(), ct);
    }

    private async Task SendSavedClientSettingsAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || _settings is null)
            return;

        if (_settings.GetAccountSettings(session.AccountName) is { Length: > 0 } accBlob)
            await session.SendPacketAsync(new SLoadClientAccountSettingPacket { Data = accBlob }.Encode(), ct, quiet: true);
        if (_settings.GetUserSettings(character.Id) is { Length: > 0 } userBlob)
            await session.SendPacketAsync(new SLoadClientUserSettingPacket { Data = userBlob }.Encode(), ct, quiet: true);
    }

    [PacketHandler(GameOpcode.C_SAVE_CLIENT_USER_SETTING, quiet: true)]
    public Task OnSaveClientUserSetting(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || _settings is null || packet.Length <= 8)
            return Task.CompletedTask;

        var req = CSaveClientUserSettingPacket.Decode(packet);
        if (req.Data.Length > 0)
            _settings.SaveUserSettings(character.Id, req.Data);
        return Task.CompletedTask;
    }

    [PacketHandler(GameOpcode.C_SAVE_CLIENT_ACCOUNT_SETTING, quiet: true)]
    public Task OnSaveClientAccountSetting(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (_settings is null || packet.Length <= 8)
            return Task.CompletedTask;

        var req = CSaveClientAccountSettingPacket.Decode(packet);
        if (req.Data.Length > 0)
            _settings.SaveAccountSettings(session.AccountName, req.Data);
        return Task.CompletedTask;
    }

    public Task<bool> LearnSkillAsync(ClientSession session, uint skillId, CancellationToken ct)
    {
        if (session.ActiveCharacter is not { } character || _settings is null || skillId == 0)
            return Task.FromResult(false);

        bool learned = _settings.LearnSkill(character.Id, skillId);
        return SendAfterAsync(learned);

        async Task<bool> SendAfterAsync(bool ok)
        {
            await SendSkillListAsync(session, ct);
            return ok;
        }
    }

    public Task<bool> OpenDressingRoomAsync(ClientSession session, CancellationToken ct) =>
        _services.OpenStyleShopAsync(session, ct);

    public Task<bool> OpenNativeShopAsync(ClientSession session, CancellationToken ct) =>
        _services.OpenNativeShopAsync(session, ct);

    private List<VisitedSectionEntry> BuildVisitedSections(CharacterRecord character)
    {
        if (_settings is null)
        {
            return
            [
                new VisitedSectionEntry { MapId = 1, GuardId = 2, SectionId = 8 },
                new VisitedSectionEntry { MapId = (uint)character.WorldId, GuardId = (uint)character.GuardId, SectionId = (uint)character.SectionId }
            ];
        }

        _settings.RecordVisitedSection(character.Id, (uint)character.WorldId, (uint)character.GuardId, (uint)character.SectionId);
        return _settings.GetVisitedSections(character.Id)
            .Select(s => new VisitedSectionEntry { MapId = s.MapId, GuardId = s.GuardId, SectionId = s.SectionId })
            .ToList();
    }

    internal async Task BroadcastPartyVitalsAsync(ClientSession session, bool hpChanged, bool mpChanged, CancellationToken ct)
    {
        if ((!hpChanged && !mpChanged) || session.ActiveCharacter is not { } character)
            return;

        var members = _parties.GetMembers(session.GameId);
        if (members.Length <= 1)
            return;

        byte[]? hpPkt = hpChanged
            ? new SPartyMemberChangeHpPacket { PlayerId = (uint)character.Id, CurrentHp = session.CurrentHp, MaxHp = session.MaxHp }.Encode()
            : null;
        byte[]? mpPkt = mpChanged
            ? new SPartyMemberChangeMpPacket { PlayerId = (uint)character.Id, CurrentMp = session.CurrentMp, MaxMp = session.MaxMp }.Encode()
            : null;

        foreach (var member in members)
        {
            if (member.GameId == session.GameId)
                continue;
            if (hpPkt is not null)
                await _world.SendToOnlineAsync(member.Session, member.GameId, hpPkt, ct, quiet: true);
            if (mpPkt is not null)
                await _world.SendToOnlineAsync(member.Session, member.GameId, mpPkt, ct, quiet: true);
        }
    }

    [PacketHandler(GameOpcode.C_VISIT_NEW_SECTION, quiet: true)]
    public async Task OnVisitNewSection(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (packet.Length < 16 || session.ActiveCharacter is not { } character)
            return;
        var req = CVisitNewSectionPacket.Decode(packet);
        bool isFirst = _settings is null || _settings.RecordVisitedSection(character.Id, req.MapId, req.GuardId, req.SectionId);
        await session.SendPacketAsync(new SVisitNewSectionPacket
        {
            IsFirstVisit = isFirst,
            MapId = req.MapId,
            GuardId = req.GuardId,
            SectionId = req.SectionId
        }.Encode(), ct, quiet: true);
        await _world.RefreshPeersAsync(session, BuildSpawnUserPacket, rebuildReceiver: false, ct);
    }

    [PacketHandler(GameOpcode.C_END_MOVIE)]
    public async Task OnEndMovie(ClientSession session, byte[] packet, CancellationToken ct)
    {
        var req = CEndMoviePacket.Decode(packet);
        Console.WriteLine($"[Session {session.SessionId}] Finished/skipped cinematic movie #{req.Movie}.");
        if (_hooks.OnMovieEnded is not null && await _hooks.OnMovieEnded(session, req.Movie, ct))
            return;
        await _world.RefreshPeersAsync(session, BuildSpawnUserPacket, rebuildReceiver: true, ct);
    }

    [PacketHandler(GameOpcode.C_SET_TARGET_INFO, quiet: true)]
    public async Task OnSetTargetInfo(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (packet.Length < 12)
            return;
        var req = CSetTargetInfoPacket.Decode(packet);
        var npc = _spatial.FindNpc(req.Target);
        if (npc is not { Alive: true, CanBeAttacked: true } || npc.Space != session.Space
            || !session.VisibleNpcIds.Contains(npc.GameId))
            return;

        await SendNpcHealthAsync(session, npc, npc.CurrentHp, ct);
        if (npc.IsBoss)
        {
            await session.SendPacketAsync(new SBossGageInfoPacket
            {
                GameId = npc.GameId,
                HuntingZoneId = (uint)npc.Template.HuntingZoneId,
                TemplateId = (uint)npc.Template.TemplateId,
                Target = npc.AggroTargetGameId,
                HpDiff = 0,
                CurHp = npc.CurrentHp,
                MaxHp = npc.MaxHp
            }.Encode(), ct, quiet: true);
        }
    }

    private static Task SendNpcHealthAsync(ClientSession session, SpawnedNpc npc, long hp, CancellationToken ct) =>
        session.SendPacketAsync(new SShowHpPacket
        {
            GameId = npc.GameId, CurHp = hp, MaxHp = npc.MaxHp, Enemy = npc.IsHostile
        }.Encode(), ct, quiet: true);

    [PacketHandler(GameOpcode.C_FACIAL_ATTACHMENT, quiet: true)]
    public Task OnFacialAttachment(ClientSession session, byte[] packet, CancellationToken ct) =>
        Task.CompletedTask;

    [PacketHandler(GameOpcode.C_SET_VISIBLE_RANGE, quiet: true)]
    public Task OnSetVisibleRange(ClientSession session, byte[] packet, CancellationToken ct) =>
        packet.Length >= 8
            ? _world.RefreshPeersAsync(session, BuildSpawnUserPacket, rebuildReceiver: true, ct)
            : Task.CompletedTask;

    [PacketHandler(GameOpcode.C_PLAYER_FLYING_LOCATION, quiet: true)]
    public async Task OnPlayerFlyingLocation(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || !session.Alive || packet.Length < 60)
            return;

        var req = CPlayerFlyingLocationPacket.Decode(packet);
        if (!ClientSession.IsWorldPosition(req.X, req.Y, req.Z))
            return;

        short heading = (short)(MathF.Atan2(req.DirY, req.DirX) * (32768f / MathF.PI));
        session.UpdatePosition(req.X, req.Y, req.Z, heading);
        byte[] flyWire = new SUserFlyingLocationPacket
        {
            GameId = session.GameId,
            Type = req.Type,
            X = req.X,
            Y = req.Y,
            Z = req.Z,
            DestX = req.DestX,
            DestY = req.DestY,
            DestZ = req.DestZ,
            ControlX = req.ControlX,
            ControlY = req.ControlY,
            ControlZ = req.ControlZ,
            DirectionX = req.DirX,
            DirectionY = req.DirY,
            DirectionZ = req.DirZ,
            Speed = 280.0f,
            RotateSpeed = 1.0f
        }.Encode();
        await _world.BroadcastInZoneAsync(session.Space, flyWire, excludeGameId: session.GameId, ct);
        await RefreshNpcVisibilityAsync(session, ct);
    }

    [PacketHandler(GameOpcode.C_UNMOUNT_VEHICLE)]
    public Task OnUnmountVehicle(ClientSession session, byte[] packet, CancellationToken ct) =>
        UnmountAsync(session, ct);

    [PacketHandler(GameOpcode.C_TELEPORT_TO_VILLAGE)]
    public async Task OnTeleportToVillage(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || !session.Alive)
            return;

        if (Array.Find(session.Config.Gameplay.ReviveLocations, rule => rule.ZoneId == session.CurrentZoneId) is { } revive)
        {
            await TeleportAsync(session, revive.Destination.ZoneId,
                revive.Destination.X, revive.Destination.Y, revive.Destination.Z, ct);
        }
        else
        {
            await TeleportAsync(session, CharacterRecord.DefaultZoneId,
                CharacterRecord.DefaultX, CharacterRecord.DefaultY, CharacterRecord.DefaultZ, ct);
        }
    }

    [PacketHandler(GameOpcode.C_REQUEST_RET_VILLAGE_INFO, quiet: true)]
    public Task OnRequestRetVillageInfo(ClientSession session, byte[] packet, CancellationToken ct) =>
        Task.CompletedTask;

    [PacketHandler(GameOpcode.C_PLAYER_LOCATION, quiet: true)]
    public async Task OnPlayerLocation(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || !session.Alive)
            return;

        var loc = CPlayerLocationPacket.Decode(packet);
        if (!ClientSession.IsWorldPosition(loc.DestX, loc.DestY, loc.DestZ)
            || !session.UpdatePosition(loc.X, loc.Y, loc.Z, loc.Heading))
            return;

        byte[] wire = new SUserLocationPacket(
            session.GameId, loc.X, loc.Y, loc.Z, loc.Heading, loc.LookDirection,
            Speed: session.MountId != 0 ? (short)280 : (short)150,
            loc.DestX, loc.DestY, loc.DestZ, loc.MoveType, loc.InShuttle != 0)
            .Encode((ushort)GameOpcode.S_USER_LOCATION);

        bool firstMovement = !session.Player.HasWorldMovement;
        session.Player.HasWorldMovement = true;
        await _world.RefreshPeersAsync(session, BuildSpawnUserPacket, rebuildReceiver: firstMovement, ct);
        await _world.BroadcastInZoneAsync(session.Space, wire, excludeGameId: session.GameId, ct);

        await RefreshNpcVisibilityAsync(session, ct);
        if (_hooks.OnPlayerMoved is not null)
            await _hooks.OnPlayerMoved(session, ct);
    }

    public async Task MountAsync(ClientSession session, uint mountId, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        if (mountId == 0)
        {
            await UnmountAsync(session, ct);
            return;
        }

        session.MountId = mountId;
        byte[] pkt = new SMountVehiclePacket { GameId = session.GameId, Id = mountId, Skill = 0 }.Encode();
        await _world.BroadcastInZoneAsync(session.Space, pkt, excludeGameId: null, ct);
        await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
    }

    public async Task UnmountAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is null || session.MountId == 0)
            return;

        session.MountId = 0;
        byte[] pkt = new SUnmountVehiclePacket { GameId = session.GameId, Skill = 0 }.Encode();
        await _world.BroadcastInZoneAsync(session.Space, pkt, excludeGameId: null, ct);
        await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
    }

    public Task ApplyAbnormalityByIdAsync(
        ClientSession session,
        uint abnormalityId,
        CancellationToken ct,
        long? durationOverrideMs = null)
    {
        if (abnormalityId == 0)
            return Task.CompletedTask;

        var info = session.Config.Patches.FindAbnormality(abnormalityId)
            ?? _catalog.FindAbnormality(abnormalityId);
        if (info is not null)
        {
            return ApplyAbnormalityAsync(
                session,
                abnormalityId,
                durationOverrideMs ?? info.DurationMs,
                ct,
                speedBonus: info.SpeedBonus,
                powerBonus: info.PowerBonus,
                enduranceBonus: info.EnduranceBonus,
                periodicHpDelta: info.PeriodicHpDelta,
                tickIntervalMs: info.TickIntervalMs);
        }

        return ApplyAbnormalityAsync(session, abnormalityId, durationOverrideMs ?? 60_000L, ct);
    }

    public async Task ApplyAbnormalityAsync(
        ClientSession session,
        uint abnormalityId,
        long durationMs,
        CancellationToken ct,
        short speedBonus = 0,
        int powerBonus = 0,
        int enduranceBonus = 0,
        int periodicHpDelta = 0,
        int tickIntervalMs = 0)
    {
        if (session.ActiveCharacter is null || !session.Alive)
            return;

        long now = Environment.TickCount64;
        long clampedDuration = Math.Clamp(durationMs, 1000, 600_000);
        long expiresAt = now + clampedDuration;
        ulong gameId = session.GameId;
        WorldSpace space = session.Space;

        bool refreshed = session.Player.ActiveAbnormalities.ContainsKey(abnormalityId);
        var record = new ActiveAbnormality(
            abnormalityId,
            gameId,
            expiresAt,
            Stacks: 1,
            SpeedBonus: speedBonus,
            PowerBonus: powerBonus,
            EnduranceBonus: enduranceBonus,
            PeriodicHpDelta: periodicHpDelta,
            TickIntervalMs: tickIntervalMs,
            NextTickAtMs: tickIntervalMs > 0 ? now + tickIntervalMs : 0);
        session.Player.ActiveAbnormalities[abnormalityId] = record;

        byte[] packet = refreshed
            ? new SAbnormalityRefreshPacket
            {
                Target = gameId,
                Id = abnormalityId,
                Duration = clampedDuration,
                Stacks = 1
            }.Encode()
            : new SAbnormalityBeginPacket
            {
                Target = gameId,
                Source = gameId,
                Id = abnormalityId,
                Duration = clampedDuration,
                Stacks = 1
            }.Encode();
        await _world.BroadcastInZoneAsync(space, packet, excludeGameId: null, ct);
        if (record.HasStatModifier)
            await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct, quiet: true);
    }

    internal async Task ClearAbnormalitiesAsync(ClientSession session, CancellationToken ct)
    {
        if (session.Player.ActiveAbnormalities.Count == 0)
            return;

        bool hadStatModifier = session.Player.ActiveAbnormalities.Values.Any(a => a.HasStatModifier);
        uint[] ids = session.Player.ActiveAbnormalities.Keys.ToArray();
        session.Player.ActiveAbnormalities.Clear();
        foreach (uint id in ids)
        {
            byte[] end = new SAbnormalityEndPacket { Target = session.GameId, Id = id }.Encode();
            await _world.BroadcastInZoneAsync(session.Space, end, excludeGameId: null, ct);
        }
        if (hadStatModifier)
            await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct, quiet: true);
    }

    public async Task SpawnCampfireAsync(ClientSession session, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        ulong fireId = (ulong)Interlocked.Increment(ref _nextBonfireGameId);
        WorldSpace space = session.Space;
        _activeBonfires[fireId] = (space, Environment.TickCount64 + 60_000L);
        byte[] spawn = new SSpawnBonfirePacket
        {
            GameId = fireId,
            Id = 600,
            X = session.X + 45f,
            Y = session.Y,
            Z = session.Z,
            Status = 1
        }.Encode();
        await _world.BroadcastInZoneAsync(space, spawn, excludeGameId: null, ct);

        // Apply campfire warmth buff & restore HP/MP
        session.Heal(hpAmount: session.MaxHp / 2, mpAmount: session.MaxMp / 2);
        await session.SendPacketAsync(session.BuildStatUpdatePacket().Encode(), ct);
        await BroadcastPartyVitalsAsync(session, hpChanged: true, mpChanged: true, ct);
        await ApplyAbnormalityAsync(session, abnormalityId: 4000, durationMs: 60_000, ct,
            periodicHpDelta: (int)Math.Max(50, session.MaxHp / 30), tickIntervalMs: 2_000);
    }

    [PacketHandler(GameOpcode.C_CHAT)]
    public async Task OnChat(ClientSession session, byte[] packet, CancellationToken ct)
    {
        if (session.ActiveCharacter is null)
            return;

        var chat = CChatPacket.Decode(packet);
        string plain = HtmlTagRegex().Replace(chat.Message, string.Empty).Trim();
        if (plain.StartsWith('!') && _hooks.TryHandleServiceCommand is not null
            && await _hooks.TryHandleServiceCommand(session, plain, ct))
            return;
        Console.WriteLine($"[Session {session.SessionId}] Chat ({session.ActiveCharacter.Name}, ch={chat.Channel}): {plain}");

        if (plain.StartsWith('!') || plain.StartsWith('/'))
        {
            if (_hooks.ExecuteGmCommand is not null)
            {
                string result = await _hooks.ExecuteGmCommand(session, plain, ct);
                await session.SendSystemChatAsync(result, ct);
            }
            return;
        }

        byte[] wire = new SChatPacket(chat.Channel, session.GameId, session.ActiveCharacter.Name, chat.Message)
            .Encode((ushort)GameOpcode.S_CHAT);
        switch (chat.Channel)
        {
            case 1 or 32: // Party / Raid
            {
                var members = _parties.GetMembers(session.GameId);
                if (members.Length == 0)
                {
                    await session.SendSystemChatAsync("You are not in a party.", ct);
                    return;
                }
                await Task.WhenAll(members.Select(m => _world.SendToOnlineAsync(m.Session, m.GameId, wire, ct)));
                break;
            }
            case 4 or 20 or 27: // Trade / LFG / Global
                await _world.BroadcastAllAsync(wire, ct);
                break;
            default: // Say (0), Area (3), etc.
                await _world.BroadcastInZoneAsync(session.Space, wire, excludeGameId: null, ct);
                break;
        }
    }

    public async Task<bool> TeleportAsync(ClientSession session, int zone, float x, float y, float z, CancellationToken ct)
    {
        if (session.Phase != SessionPhase.InWorld || session.ActiveCharacter is not { } character
            || zone <= 0 || !ClientSession.IsWorldPosition(x, y, z))
            return false;

        _characters.UpdateLocation(character.Id, zone, x, y, z, session.Heading);
        await LoadPersistedLocationAsync(session, zone, x, y, z, ct);
        return true;
    }

    internal async Task LoadPersistedLocationAsync(ClientSession session, int zone, float x, float y, float z,
        CancellationToken ct, short? heading = null)
    {
        var previousSpace = session.Space;
        session.BeginWorldLoad(zone, x, y, z, heading);
        try
        {
            await _world.HideAsync(session, ct);
        }
        finally
        {
            await SetCompanionAsync(session, null, CancellationToken.None);
            await RemoveInstanceAsync(previousSpace);
        }
        _hooks.OnClearTransientState?.Invoke(session);
        await session.SendPacketAsync(new SLoadTopoPacket(zone, x, y, z).Encode((ushort)GameOpcode.S_LOAD_TOPO), ct);
    }

    private byte[] BuildSpawnUserPacket(ClientSession peer)
    {
        var ch = peer.ActiveCharacter!;
        byte[] app = new byte[8];
        Array.Copy(ch.Appearance, app, Math.Min(ch.Appearance.Length, 8));
        var gear = _hooks.GetAppearance?.Invoke(ch.Id) ?? CharacterAppearance.Empty;

        return new SSpawnUserPacket
        {
            Name = ch.Name,
            Details = ch.Details,
            Shape = ch.Shape,
            ServerId = 2800,
            PlayerId = (uint)ch.Id,
            GameId = peer.GameId,
            X = peer.X,
            Y = peer.Y,
            Z = peer.Z,
            Heading = peer.Heading,
            Relation = 1,
            TemplateId = peer.TemplateId,
            WalkSpeed = 50,
            RunSpeed = (short)(peer.MountId > 0 ? 280 : 150),
            Status = (short)(peer.InCombatStance ? 1 : 0),
            Visible = true,
            Alive = peer.Alive,
            Appearance = app,
            Weapon = gear.Weapon,
            Body = gear.Body,
            Hand = gear.Hand,
            Feet = gear.Feet,
            Underwear = gear.Underwear,
            Head = gear.Head,
            Face = gear.Face,
            Mount = (int)peer.MountId,
            WeaponEnchant = gear.WeaponEnchant,
            Level = peer.Level,
            StyleHead = gear.StyleHead,
            StyleFace = gear.StyleFace,
            StyleBack = gear.StyleBack,
            StyleWeapon = gear.StyleWeapon,
            StyleBody = gear.StyleBody,
            StyleFootprint = gear.StyleFootprint,
            PartyId = _parties.GetPartyId(peer.GameId),
            Appearance2 = ch.Appearance2,
            Scale = 1.0f
        }.Encode();
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();
}
