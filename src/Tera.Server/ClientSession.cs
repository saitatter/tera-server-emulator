// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Tera.Crypto;
using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Protocol.Packets;

namespace Tera.Server;

/// <summary>
/// Manages a single connected TERA game client: unencrypted 4x128-byte key exchange,
/// encrypted packet framing, lobby character management, and world entry/movement/chat.
/// </summary>
public sealed partial class ClientSession
{
    private static readonly byte[] InitialGreeting = [0x01, 0x00, 0x00, 0x00];

    private readonly long _sessionId;
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly OpcodeMap _opcodes;
    private readonly ServerConfig _config;
    private readonly ICharacterStore _characters;
    private readonly WorldManager _world;
    private readonly GameDataCatalog _catalog;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private TeraSessionCrypto? _crypto;
    private string _accountName = "dev";
    private CharacterRecord? _activeCharacter;
    private ulong _gameId;
    private uint _templateId;
    private uint _nextActionId = 1;
    private ulong _nextNpcGameId = 0x0000A000_00000001UL;
    private float _x;
    private float _y;
    private float _z;
    private short _heading;

    public int CurrentZoneId { get; private set; }

    public ClientSession(
        long sessionId,
        TcpClient tcp,
        OpcodeMap opcodes,
        ServerConfig config,
        ICharacterStore characters,
        WorldManager world,
        GameDataCatalog catalog)
    {
        _sessionId = sessionId;
        _tcp = tcp;
        _stream = tcp.GetStream();
        _opcodes = opcodes;
        _config = config;
        _characters = characters;
        _world = world;
        _catalog = catalog;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        string remote = _tcp.Client.RemoteEndPoint?.ToString() ?? "unknown";
        Console.WriteLine($"[Session {_sessionId}] Connected from {remote}");

        try
        {
            await PerformHandshakeAsync(ct);
            Console.WriteLine($"[Session {_sessionId}] Crypto handshake complete.");

            await PacketLoopAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // Server shutting down
        }
        catch (EndOfStreamException)
        {
            Console.WriteLine($"[Session {_sessionId}] Client disconnected.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Session {_sessionId}] Error: {ex.Message}");
        }
        finally
        {
            SaveAndLeaveWorld();
            _tcp.Dispose();
            _sendLock.Dispose();
            Console.WriteLine($"[Session {_sessionId}] Closed.");
        }
    }

    private void SaveAndLeaveWorld()
    {
        if (_activeCharacter is not null)
        {
            _characters.UpdateLocation(_activeCharacter.Id, CurrentZoneId, _x, _y, _z, _heading);
            _world.Leave(_gameId);
            byte[] despawn = new SDespawnUserPacket { GameId = _gameId, Type = 1 }.Encode();
            _ = _world.BroadcastInZoneAsync(CurrentZoneId, despawn, excludeGameId: _gameId, CancellationToken.None);
            _activeCharacter = null;
        }
    }

    private async Task PerformHandshakeAsync(CancellationToken ct)
    {
        await _stream.WriteAsync(InitialGreeting, ct);

        byte[] clientKey1 = new byte[KeyUtils.KeySize];
        byte[] clientKey2 = new byte[KeyUtils.KeySize];
        byte[] serverKey1 = RandomNumberGenerator.GetBytes(KeyUtils.KeySize);
        byte[] serverKey2 = RandomNumberGenerator.GetBytes(KeyUtils.KeySize);

        await ReadExactAsync(clientKey1, ct);
        await _stream.WriteAsync(serverKey1, ct);
        await ReadExactAsync(clientKey2, ct);
        await _stream.WriteAsync(serverKey2, ct);

        _crypto = TeraSessionCrypto.CreateServer(clientKey1, clientKey2, serverKey1, serverKey2);
    }

    private async Task PacketLoopAsync(CancellationToken ct)
    {
        byte[] header = new byte[PacketReader.HeaderSize];

        while (!ct.IsCancellationRequested)
        {
            await ReadExactAsync(header, ct);
            _crypto!.Decrypt(header);

            ushort length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0, 2));
            ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2, 2));

            if (length < PacketReader.HeaderSize)
                throw new InvalidDataException($"Invalid packet length {length} (opcode 0x{opcode:X4}).");

            byte[] packet = new byte[length];
            Buffer.BlockCopy(header, 0, packet, 0, PacketReader.HeaderSize);

            int bodyLength = length - PacketReader.HeaderSize;
            if (bodyLength > 0)
            {
                await ReadExactAsync(packet.AsMemory(PacketReader.HeaderSize, bodyLength), ct);
                _crypto.Decrypt(packet.AsSpan(PacketReader.HeaderSize, bodyLength));
            }

            await HandlePacketAsync(opcode, packet, ct);
        }
    }

    private async Task HandlePacketAsync(ushort opcode, byte[] packet, CancellationToken ct)
    {
        string name = _opcodes.GetNameOrHex(opcode);

        if (name != "C_PLAYER_LOCATION" && name != "C_REQUEST_GAMESTAT_PING")
            Console.WriteLine($"[Session {_sessionId}] C->S {name} ({packet.Length} bytes)");

        switch (name)
        {
            case "C_CHECK_VERSION":
                await HandleCheckVersionAsync(packet, ct);
                return;

            case "C_LOGIN_ARBITER":
                await HandleLoginArbiterAsync(packet, ct);
                return;

            case "C_SET_VISIBLE_RANGE":
            case "C_HARDWARE_INFO":
            case "C_LOAD_TOPO_PROGRESS":
            case "C_VISIT_NEW_SECTION":
            case "C_CLIENT_LOG":
            case "C_UPDATE_CONTENTS_PLAYTIME":
            case "C_LOAD_BATTLE_PASS_INFO":
            case "C_AVAILABLE_EVENT_MATCHING_LIST":
            case "C_REQUEST_SERVANT_INFO_LIST":
            case "C_REQUEST_SERVANT_ADVENTURE_LIST":
            case "C_REQUEST_GUILD_PERK_LIST":
            case "C_REQUEST_INGAMESTORE_PRODUCT_LIST":
            case "C_EVENT_GUIDE":
            case "C_TRADE_BROKER_HIGHEST_ITEM_LEVEL":
            case "C_RQ_SKILL_POLISHING_EXP_INFO":
            case "C_RQ_SKILL_POLISHING_LIST":
            case "C_CLASS_ENHANCE_SKILL_LIST":
                return;

            case "C_SERVER_TIME":
                await SendPacketAsync(new SServerTimePacket { Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }.Encode(), ct);
                return;

            case "C_GUARD_PK_POLICY":
                await SendPacketAsync(new SGuardPkPolicyPacket { CanCombat = false }.Encode(), ct);
                return;

            case "C_SHOW_ITEMLIST":
                await SendInventoryAsync(ct);
                return;

            case "C_START_SKILL":
                await HandleStartSkillAsync(packet, ct);
                return;

            case "C_SKILL_LEARN_LIST":
                await SendPacketAsync(new SSkillLearnListPacket().Encode(), ct);
                return;

            case "C_GET_USER_LIST":
                await HandleGetUserListAsync(ct);
                return;

            case "C_CAN_CREATE_USER":
                await HandleCanCreateUserAsync(ct);
                return;

            case "C_STR_EVALUATE_LIST":
                await HandleStrEvaluateListAsync(packet, ct);
                return;

            case "C_CHECK_USERNAME":
                await HandleCheckUserNameAsync(packet, ct);
                return;

            case "C_CREATE_USER":
                await HandleCreateUserAsync(packet, ct);
                return;

            case "C_DELETE_USER":
                await HandleDeleteUserAsync(packet, ct);
                return;

            case "C_CHANGE_USER_LOBBY_SLOT_ID":
                HandleChangeLobbySlot(packet);
                return;

            case "C_SELECT_USER":
                await HandleSelectUserAsync(packet, ct);
                return;

            case "C_LOAD_TOPO_FIN":
                await HandleLoadTopoFinAsync(ct);
                return;

            case "C_PLAYER_LOCATION":
                await HandlePlayerLocationAsync(packet, ct);
                return;

            case "C_CHAT":
                await HandleChatAsync(packet, ct);
                return;

            case "C_REQUEST_GAMESTAT_PING":
                await SendByNameAsync("S_RESPONSE_GAMESTAT_PONG", code => new SResponseGamestatPongPacket().Encode(code), ct, quiet: true);
                return;

            case "C_SIMPLE_TIP_REPEAT_CHECK":
            {
                var req = CSimpleTipRepeatCheckPacket.Decode(packet);
                await SendByNameAsync("S_SIMPLE_TIP_REPEAT_CHECK", code => new SSimpleTipRepeatCheckPacket(req.TipId, false).Encode(code), ct);
                return;
            }

            case "C_RETURN_TO_LOBBY":
                SaveAndLeaveWorld();
                await SendByNameAsync("S_RETURN_TO_LOBBY", code => new SReturnToLobbyPacket().Encode(code), ct);
                return;

            default:
                int previewLen = Math.Min(packet.Length, 32);
                Console.WriteLine($"[Session {_sessionId}] Unhandled payload preview: {Convert.ToHexString(packet.AsSpan(0, previewLen))}");
                return;
        }
    }

    private async Task HandleCheckVersionAsync(byte[] packet, CancellationToken ct)
    {
        var req = CCheckVersionPacket.Decode(packet);
        string versions = string.Join(", ", req.Versions.Select(v => $"[{v.Index}]={v.Value}"));
        Console.WriteLine($"[Session {_sessionId}] Client versions: {versions}");

        await SendByNameAsync("S_CHECK_VERSION", code => new SCheckVersionPacket(true).Encode(code), ct);
    }

    private async Task HandleLoginArbiterAsync(byte[] packet, CancellationToken ct)
    {
        var login = CLoginArbiterPacket.Decode(packet);
        _accountName = string.IsNullOrWhiteSpace(login.AccountName) ? "dev" : login.AccountName;
        Console.WriteLine($"[Session {_sessionId}] Login request: account='{_accountName}', patch={login.PatchVersion}, lang={login.Language}, ticketLen={login.Ticket.Length}");

        await SendByNameAsync("S_LOADING_SCREEN_CONTROL_INFO", code => new SLoadingScreenControlInfoPacket(false).Encode(code), ct);
        await SendByNameAsync("S_REMAIN_PLAY_TIME", code => new SRemainPlayTimePacket().Encode(code), ct);
        await SendByNameAsync("S_LOGIN_ARBITER", code => new SLoginArbiterPacket(true).Encode(code), ct);
        await SendByNameAsync("S_LOGIN_ACCOUNT_INFO", code => new SLoginAccountInfoPacket(_config.ServerName, 1).Encode(code), ct);
    }

    private async Task HandleGetUserListAsync(CancellationToken ct)
    {
        IReadOnlyList<CharacterRecord> stored = _characters.GetByAccount(_accountName);
        var entries = stored.Select(c => new LobbyCharacterEntry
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
            LastLogoutTime = c.LastLogoutTime,
            LobbySlot = c.LobbySlot
        }).ToList();

        Console.WriteLine($"[Session {_sessionId}] Sending {entries.Count} character(s) for account '{_accountName}'.");
        await SendByNameAsync("S_GET_USER_LIST", code => new SGetUserListPacket(entries, _config.MaxCharactersPerAccount).Encode(code), ct);
    }

    private async Task HandleCanCreateUserAsync(CancellationToken ct)
    {
        int count = _characters.GetByAccount(_accountName).Count;
        bool canCreate = count < _config.MaxCharactersPerAccount;
        await SendByNameAsync("S_CAN_CREATE_USER", code => new SCanCreateUserPacket(canCreate).Encode(code), ct);
    }

    private async Task HandleStrEvaluateListAsync(byte[] packet, CancellationToken ct)
    {
        var req = CStrEvaluateListPacket.Decode(packet);
        uint result = string.IsNullOrWhiteSpace(req.Name) || req.Name.Length < 2 || req.Name.Length > 16 ? 1u : 0u;
        Console.WriteLine($"[Session {_sessionId}] Evaluate name '{req.Name}' (type={req.Type}) -> result={result}");
        await SendByNameAsync("S_STR_EVALUATE_LIST", code => new SStrEvaluateListPacket(req.Name, req.Type, result).Encode(code), ct);
    }

    private async Task HandleCheckUserNameAsync(byte[] packet, CancellationToken ct)
    {
        var req = CCheckUserNamePacket.Decode(packet);
        bool ok = !string.IsNullOrWhiteSpace(req.Name) && !_characters.IsNameTaken(req.Name);
        Console.WriteLine($"[Session {_sessionId}] Check username '{req.Name}' -> ok={ok}");
        await SendByNameAsync("S_CHECK_USERNAME", code => new SCheckUserNamePacket(ok).Encode(code), ct);
    }

    private async Task HandleCreateUserAsync(byte[] packet, CancellationToken ct)
    {
        var req = CCreateUserPacket.Decode(packet);
        if (string.IsNullOrWhiteSpace(req.Name) || _characters.IsNameTaken(req.Name))
        {
            Console.WriteLine($"[Session {_sessionId}] Create character '{req.Name}' rejected (invalid or taken).");
            await SendByNameAsync("S_CREATE_USER", code => new SCreateUserPacket(false).Encode(code), ct);
            return;
        }

        int newId = _characters.Create(new CharacterRecord
        {
            AccountName = _accountName,
            Name = req.Name,
            Gender = req.Gender,
            Race = req.Race,
            Class = req.Class,
            Appearance = req.Appearance,
            Details = req.Details,
            Shape = req.Shape,
            Appearance2 = req.Appearance2
        });

        Console.WriteLine($"[Session {_sessionId}] Created character id={newId} name='{req.Name}' (race={req.Race}, gender={req.Gender}, class={req.Class}).");
        await SendByNameAsync("S_CREATE_USER", code => new SCreateUserPacket(true).Encode(code), ct);
    }

    private async Task HandleDeleteUserAsync(byte[] packet, CancellationToken ct)
    {
        var req = CDeleteUserPacket.Decode(packet);
        bool deleted = _characters.Delete(req.CharacterId, _accountName);
        Console.WriteLine($"[Session {_sessionId}] Delete character id={req.CharacterId} -> deleted={deleted}");
        await SendByNameAsync("S_DELETE_USER", code => new SDeleteUserPacket(deleted).Encode(code), ct);
    }

    private void HandleChangeLobbySlot(byte[] packet)
    {
        var req = CChangeUserLobbySlotIdPacket.Decode(packet);
        _characters.UpdateLobbySlots(_accountName, req.Positions);
        Console.WriteLine($"[Session {_sessionId}] Updated {req.Positions.Count} lobby slot(s).");
    }

    private async Task HandleSelectUserAsync(byte[] packet, CancellationToken ct)
    {
        var req = CSelectUserPacket.Decode(packet);
        var character = _characters.GetById(req.CharacterId);
        if (character is null || !string.Equals(character.AccountName, _accountName, StringComparison.Ordinal))
        {
            Console.WriteLine($"[Session {_sessionId}] Select character id={req.CharacterId} denied.");
            return;
        }

        _activeCharacter = character;
        _gameId = 0x00008000_00000000UL | (uint)character.Id;
        CurrentZoneId = character.ZoneId;
        _x = character.X;
        _y = character.Y;
        _z = character.Z;
        _heading = character.Heading;

        _templateId = TeraTemplateId.Compute(character.Race, character.Gender, character.Class);
        Console.WriteLine($"[Session {_sessionId}] Entering world as '{character.Name}' (id={character.Id}, template={_templateId}, zone={CurrentZoneId}, pos=({_x:F1},{_y:F1},{_z:F1}))");

        await SendByNameAsync("S_SELECT_USER", code => new SSelectUserPacket().Encode(code), ct);
        await SendByNameAsync("S_LOGIN", code => new SLoginPacket
        {
            GameId = _gameId,
            ServerId = 2800,
            DbId = character.Id,
            Name = character.Name,
            TemplateId = _templateId,
            Appearance = character.Appearance,
            Details = character.Details,
            Shape = character.Shape,
            Appearance2 = character.Appearance2,
            Level = (short)character.Level
        }.Encode(code), ct);

        await SendByNameAsync("S_LOAD_TOPO", code => new SLoadTopoPacket(CurrentZoneId, _x, _y, _z).Encode(code), ct);
    }

    private async Task HandleLoadTopoFinAsync(CancellationToken ct)
    {
        if (_activeCharacter is null)
            return;

        _world.Join(_gameId, this);
        Console.WriteLine($"[Session {_sessionId}] Spawning '{_activeCharacter.Name}' in zone {CurrentZoneId} at ({_x:F1}, {_y:F1}, {_z:F1})");

        await SendByNameAsync("S_SPAWN_ME", code => new SSpawnMePacket(_gameId, _x, _y, _z, _heading).Encode(code), ct);
        await SendByNameAsync("S_CURRENT_CHANNEL", code => new SCurrentChannelPacket(CurrentZoneId).Encode(code), ct);
        await SendPacketAsync(new SServerTimePacket { Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }.Encode(), ct);
        await SendPacketAsync(new SGuardPkPolicyPacket { CanCombat = false }.Encode(), ct);
        await SendPacketAsync(new SPlayerStatUpdatePacket
        {
            Level = (short)_activeCharacter.Level,
            Hp = 5000,
            MaxHp = 5000,
            Mp = 2000,
            MaxMp = 2000
        }.Encode(), ct);
        var starterSkills = _catalog.GetStarterSkills(_templateId, maxCount: 24)
            .Select(id => new SkillListEntry { Id = id, Active = true })
            .ToList();
        await SendPacketAsync(new SSkillListPacket { Skills = starterSkills }.Encode(), ct);
        await SendInventoryAsync(ct);

        // Spawn a nearby sample NPC from the loaded DataCenter if available
        var sampleNpc = _catalog.FindNpcsByZone(CurrentZoneId, limit: 1).FirstOrDefault()
            ?? _catalog.FindNpcsByZone(63, limit: 1).FirstOrDefault();
        if (sampleNpc is not null)
        {
            await SpawnNpcNearPlayerAsync(sampleNpc, 150f, 0f, ct);
        }

        await SendSystemChatAsync($"Welcome to {_config.ServerName}! Loaded {starterSkills.Count} class skills. Commands: /pos, /velika, /tp, /spawn <hz> <tid>, /npcs <hz>", ct);
    }

    private async Task SendInventoryAsync(CancellationToken ct)
    {
        if (_activeCharacter is null)
            return;

        await SendPacketAsync(new SItemlistPacket
        {
            GameId = _gameId,
            Container = 0,
            Pocket = 0,
            NumPockets = 1,
            Size = 72,
            Money = 100000,
            First = true,
            More = false,
            LastInBatch = true,
            Open = true,
            Requested = true
        }.Encode(), ct);
    }

    private async Task HandleStartSkillAsync(byte[] packet, CancellationToken ct)
    {
        if (_activeCharacter is null)
            return;

        var req = CStartSkillPacket.Decode(packet);
        uint actionId = Interlocked.Increment(ref _nextActionId);
        _x = req.X;
        _y = req.Y;
        _z = req.Z;
        _heading = req.Heading;

        byte[] stage = new SActionStagePacket
        {
            GameId = _gameId,
            X = req.X,
            Y = req.Y,
            Z = req.Z,
            Heading = req.Heading,
            TemplateId = _templateId,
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

        await _world.BroadcastInZoneAsync(CurrentZoneId, stage, excludeGameId: null, ct);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(400, ct);
                byte[] end = new SActionEndPacket
                {
                    GameId = _gameId,
                    X = _x,
                    Y = _y,
                    Z = _z,
                    Heading = _heading,
                    TemplateId = _templateId,
                    SkillId = req.SkillId,
                    Type = 0,
                    ActionId = actionId
                }.Encode();
                await _world.BroadcastInZoneAsync(CurrentZoneId, end, excludeGameId: null, ct);
            }
            catch
            {
                // Session closed during skill animation
            }
        }, ct);
    }

    private async Task HandlePlayerLocationAsync(byte[] packet, CancellationToken ct)
    {
        if (_activeCharacter is null)
            return;

        var loc = CPlayerLocationPacket.Decode(packet);
        _x = loc.X;
        _y = loc.Y;
        _z = loc.Z;
        _heading = loc.Heading;

        if (_opcodes.TryGetOpcode("S_USER_LOCATION", out ushort code))
        {
            byte[] wire = new SUserLocationPacket(
                _gameId, loc.X, loc.Y, loc.Z, loc.Heading, loc.LookDirection,
                Speed: 150, loc.DestX, loc.DestY, loc.DestZ, loc.MoveType, loc.InShuttle != 0).Encode(code);

            await _world.BroadcastInZoneAsync(CurrentZoneId, wire, excludeGameId: _gameId, ct);
        }
    }

    private async Task HandleChatAsync(byte[] packet, CancellationToken ct)
    {
        if (_activeCharacter is null)
            return;

        var chat = CChatPacket.Decode(packet);
        string plain = StripHtmlTags(chat.Message).Trim();
        Console.WriteLine($"[Session {_sessionId}] Chat ({_activeCharacter.Name}, ch={chat.Channel}): {plain}");

        if (plain.StartsWith('/'))
        {
            await HandleSlashCommandAsync(plain, ct);
            return;
        }

        if (_opcodes.TryGetOpcode("S_CHAT", out ushort code))
        {
            byte[] wire = new SChatPacket(chat.Channel, _gameId, _activeCharacter.Name, chat.Message).Encode(code);
            await _world.BroadcastInZoneAsync(CurrentZoneId, wire, excludeGameId: null, ct);
        }
    }

    private async Task HandleSlashCommandAsync(string command, CancellationToken ct)
    {
        string[] parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string cmd = parts[0].ToLowerInvariant();

        switch (cmd)
        {
            case "/pos":
                await SendSystemChatAsync($"Zone={CurrentZoneId} X={_x:F1} Y={_y:F1} Z={_z:F1} Heading={_heading}", ct);
                break;

            case "/velika":
                await TeleportAsync(7005, 2684f, 9494f, 1720f, ct);
                break;

            case "/tp" when parts.Length >= 5
                && int.TryParse(parts[1], out int zone)
                && float.TryParse(parts[2], CultureInfo.InvariantCulture, out float x)
                && float.TryParse(parts[3], CultureInfo.InvariantCulture, out float y)
                && float.TryParse(parts[4], CultureInfo.InvariantCulture, out float z):
                await TeleportAsync(zone, x, y, z, ct);
                break;

            case "/spawn" when parts.Length >= 3
                && int.TryParse(parts[1], out int hzId)
                && int.TryParse(parts[2], out int npcTid):
            {
                if (_catalog.TryGetNpc(hzId, npcTid, out var npc) && npc is not null)
                {
                    await SpawnNpcNearPlayerAsync(npc, 120f, 0f, ct);
                    await SendSystemChatAsync($"Spawned NPC '{npc.Name}' (hz={npc.HuntingZoneId}, tid={npc.TemplateId}, lv={npc.Level}, hp={npc.MaxHp})", ct);
                }
                else
                {
                    await SendSystemChatAsync($"NPC not found in DataCenter (hz={hzId}, tid={npcTid}). Try /npcs {hzId}", ct);
                }
                break;
            }

            case "/npcs" when parts.Length >= 2 && int.TryParse(parts[1], out int listHz):
            {
                var found = _catalog.FindNpcsByZone(listHz, limit: 5).ToList();
                if (found.Count == 0)
                {
                    await SendSystemChatAsync($"No NPCs found for huntingZoneId={listHz}.", ct);
                }
                else
                {
                    string summary = string.Join(" | ", found.Select(n => $"{n.TemplateId}:{n.Name}"));
                    await SendSystemChatAsync($"Zone {listHz} NPCs: {summary}", ct);
                }
                break;
            }

            default:
                await SendSystemChatAsync("Unknown command. Try /pos, /velika, /tp <zone> <x> <y> <z>, /spawn <hz> <tid>, /npcs <hz>", ct);
                break;
        }
    }

    private async Task SpawnNpcNearPlayerAsync(NpcTemplateInfo npc, float offsetX, float offsetY, CancellationToken ct)
    {
        ulong npcGameId = Interlocked.Increment(ref _nextNpcGameId);
        byte[] pkt = new SSpawnNpcPacket
        {
            GameId = npcGameId,
            X = _x + offsetX,
            Y = _y + offsetY,
            Z = _z,
            Heading = _heading,
            Relation = npc.IsVillager ? 1u : 12u,
            TemplateId = (uint)npc.TemplateId,
            HuntingZoneId = (ushort)npc.HuntingZoneId,
            Villager = npc.IsVillager,
            Aggressive = !npc.IsVillager
        }.Encode();

        await _world.BroadcastInZoneAsync(CurrentZoneId, pkt, excludeGameId: null, ct);
    }

    private async Task TeleportAsync(int zone, float x, float y, float z, CancellationToken ct)
    {
        CurrentZoneId = zone;
        _x = x;
        _y = y;
        _z = z;

        if (_activeCharacter is not null)
            _characters.UpdateLocation(_activeCharacter.Id, zone, x, y, z, _heading);

        await SendByNameAsync("S_LOAD_TOPO", code => new SLoadTopoPacket(zone, x, y, z).Encode(code), ct);
    }

    private async Task SendSystemChatAsync(string text, CancellationToken ct)
    {
        await SendByNameAsync(
            "S_CHAT",
            code => new SChatPacket(0, 0, "System", $"<FONT>{text}</FONT>", IsGm: true).Encode(code),
            ct);
    }

    private async Task SendByNameAsync(string opcodeName, Func<ushort, byte[]> encode, CancellationToken ct, bool quiet = false)
    {
        if (!_opcodes.TryGetOpcode(opcodeName, out ushort code))
        {
            Console.WriteLine($"[Session {_sessionId}] Warning: opcode '{opcodeName}' not registered.");
            return;
        }

        await SendPacketAsync(encode(code), ct, quiet);
    }

    public async Task SendPacketAsync(byte[] packet, CancellationToken ct, bool quiet = false)
    {
        if (_crypto is null)
            throw new InvalidOperationException("Cannot send encrypted packet before handshake completes.");

        ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(2, 2));
        string name = _opcodes.GetNameOrHex(opcode);

        byte[] wire = (byte[])packet.Clone();

        await _sendLock.WaitAsync(ct);
        try
        {
            _crypto.Encrypt(wire);
            await _stream.WriteAsync(wire, ct);
        }
        finally
        {
            _sendLock.Release();
        }

        if (!quiet)
            Console.WriteLine($"[Session {_sessionId}] S->C {name} ({packet.Length} bytes)");
    }

    private async Task ReadExactAsync(Memory<byte> buffer, CancellationToken ct)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = await _stream.ReadAsync(buffer[totalRead..], ct);
            if (read == 0)
                throw new EndOfStreamException();
            totalRead += read;
        }
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    private static string StripHtmlTags(string input) => HtmlTagRegex().Replace(input, string.Empty);
}
