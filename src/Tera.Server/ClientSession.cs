// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using Tera.Crypto;
using Tera.Database;
using Tera.Protocol;
using Tera.Protocol.Packets;

namespace Tera.Server;

/// <summary>
/// Manages a single connected TERA game client: unencrypted 4x128-byte key exchange,
/// encrypted packet framing, and named-opcode packet dispatch.
/// </summary>
public sealed class ClientSession
{
    private static readonly byte[] InitialGreeting = [0x01, 0x00, 0x00, 0x00];

    private readonly long _sessionId;
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly OpcodeMap _opcodes;
    private readonly ServerConfig _config;
    private readonly ICharacterStore _characters;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private TeraSessionCrypto? _crypto;
    private string _accountName = "dev";

    public ClientSession(
        long sessionId,
        TcpClient tcp,
        OpcodeMap opcodes,
        ServerConfig config,
        ICharacterStore characters)
    {
        _sessionId = sessionId;
        _tcp = tcp;
        _stream = tcp.GetStream();
        _opcodes = opcodes;
        _config = config;
        _characters = characters;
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
            _tcp.Dispose();
            _sendLock.Dispose();
            Console.WriteLine($"[Session {_sessionId}] Closed.");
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

        Console.WriteLine($"[Session {_sessionId}] Selected character id={character.Id} name='{character.Name}' (world entry next!).");
        await SendByNameAsync("S_SELECT_USER", code => new SSelectUserPacket().Encode(code), ct);
    }

    private async Task SendByNameAsync(string opcodeName, Func<ushort, byte[]> encode, CancellationToken ct)
    {
        if (!_opcodes.TryGetOpcode(opcodeName, out ushort code))
        {
            Console.WriteLine($"[Session {_sessionId}] Warning: opcode '{opcodeName}' not registered.");
            return;
        }

        await SendPacketAsync(encode(code), ct);
    }

    public async Task SendPacketAsync(byte[] packet, CancellationToken ct)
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
}
