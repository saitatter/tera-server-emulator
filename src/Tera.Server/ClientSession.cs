// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using Tera.Crypto;
using Tera.Database;
using Tera.Protocol;
using Tera.Protocol.Generated;
using Tera.Protocol.Packets;
using Tera.Server.Dispatching;

namespace Tera.Server;

/// <summary>
/// Manages a single connected TERA game client: unencrypted 4x128-byte key exchange,
/// encrypted packet framing, session state, and delegation to <see cref="PacketDispatcher"/>.
/// </summary>
public sealed class ClientSession
{
    private static readonly byte[] InitialGreeting = [0x01, 0x00, 0x00, 0x00];

    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly OpcodeMap _opcodes;
    private readonly ICharacterStore _characters;
    private readonly WorldManager _world;
    private readonly PacketDispatcher _dispatcher;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private TeraSessionCrypto? _crypto;

    public long SessionId { get; }
    public ServerConfig Config { get; }
    public string AccountName { get; set; } = "dev";
    public CharacterRecord? ActiveCharacter { get; private set; }
    public ulong GameId { get; private set; }
    public uint TemplateId { get; private set; }
    public int CurrentZoneId { get; set; }
    public float X { get; private set; }
    public float Y { get; private set; }
    public float Z { get; private set; }
    public short Heading { get; private set; }

    public ClientSession(
        long sessionId,
        TcpClient tcp,
        OpcodeMap opcodes,
        ServerConfig config,
        ICharacterStore characters,
        WorldManager world,
        PacketDispatcher dispatcher)
    {
        SessionId = sessionId;
        _tcp = tcp;
        _stream = tcp.GetStream();
        _opcodes = opcodes;
        Config = config;
        _characters = characters;
        _world = world;
        _dispatcher = dispatcher;
    }

    public void AttachCharacter(CharacterRecord character)
    {
        ActiveCharacter = character;
        GameId = 0x00008000_00000000UL | (uint)character.Id;
        TemplateId = TeraTemplateId.Compute(character.Race, character.Gender, character.Class);
        CurrentZoneId = character.ZoneId;
        X = character.X;
        Y = character.Y;
        Z = character.Z;
        Heading = character.Heading;
    }

    public void UpdatePosition(float x, float y, float z, short heading)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
            return;

        if (MathF.Abs(x) > 1_000_000f || MathF.Abs(y) > 1_000_000f || MathF.Abs(z) > 1_000_000f)
            return;

        // Ignore subnormal/origin corruption (e.g. from malformed packet decode)
        if (MathF.Abs(x) < 1e-3f && MathF.Abs(y) < 1e-3f && MathF.Abs(z) < 1e-3f)
            return;

        X = x;
        Y = y;
        Z = z;
        Heading = heading;
    }

    public void SaveAndLeaveWorld()
    {
        if (ActiveCharacter is not null)
        {
            _characters.UpdateLocation(ActiveCharacter.Id, CurrentZoneId, X, Y, Z, Heading);
            _world.Leave(GameId);
            byte[] despawn = new SDespawnUserPacket { GameId = GameId, Type = 1 }.Encode();
            _ = _world.BroadcastInZoneAsync(CurrentZoneId, despawn, excludeGameId: GameId, CancellationToken.None);
            ActiveCharacter = null;
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        string remote = _tcp.Client.RemoteEndPoint?.ToString() ?? "unknown";
        Console.WriteLine($"[Session {SessionId}] Connected from {remote}");

        try
        {
            await PerformHandshakeAsync(ct);
            Console.WriteLine($"[Session {SessionId}] Crypto handshake complete.");

            await PacketLoopAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // Server shutting down
        }
        catch (EndOfStreamException)
        {
            Console.WriteLine($"[Session {SessionId}] Client disconnected.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Session {SessionId}] Error: {ex.Message}");
        }
        finally
        {
            SaveAndLeaveWorld();
            _tcp.Dispose();
            _sendLock.Dispose();
            Console.WriteLine($"[Session {SessionId}] Closed.");
        }
    }

    public Task SendSystemChatAsync(string text, CancellationToken ct) =>
        SendPacketAsync(
            new SChatPacket(0, 0, "System", $"<FONT>{text}</FONT>", IsGm: true).Encode((ushort)GameOpcode.S_CHAT),
            ct);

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
            Console.WriteLine($"[Session {SessionId}] S->C {name} ({packet.Length} bytes)");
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

            await _dispatcher.DispatchAsync(this, _opcodes, opcode, packet, ct);
        }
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
