// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using Tera.Crypto;
using Tera.Protocol;
using Tera.Protocol.Packets;

namespace Tera.Server;

/// <summary>
/// Manages a single connected TERA game client: unencrypted 4x128-byte key exchange,
/// encrypted packet framing, and packet dispatch.
/// </summary>
public sealed class ClientSession
{
    private static readonly byte[] InitialGreeting = [0x01, 0x00, 0x00, 0x00];

    private readonly long _sessionId;
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly OpcodeMap _opcodes;
    private readonly ServerConfig _config;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private TeraSessionCrypto? _crypto;

    public ClientSession(long sessionId, TcpClient tcp, OpcodeMap opcodes, ServerConfig config)
    {
        _sessionId = sessionId;
        _tcp = tcp;
        _stream = tcp.GetStream();
        _opcodes = opcodes;
        _config = config;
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
        // 1. Server sends initial 4-byte greeting (01 00 00 00)
        await _stream.WriteAsync(InitialGreeting, ct);

        byte[] clientKey1 = new byte[KeyUtils.KeySize];
        byte[] clientKey2 = new byte[KeyUtils.KeySize];
        byte[] serverKey1 = RandomNumberGenerator.GetBytes(KeyUtils.KeySize);
        byte[] serverKey2 = RandomNumberGenerator.GetBytes(KeyUtils.KeySize);

        // 2. Client -> Server: clientKey1 (128 bytes)
        await ReadExactAsync(clientKey1, ct);

        // 3. Server -> Client: serverKey1 (128 bytes)
        await _stream.WriteAsync(serverKey1, ct);

        // 4. Client -> Server: clientKey2 (128 bytes)
        await ReadExactAsync(clientKey2, ct);

        // 5. Server -> Client: serverKey2 (128 bytes)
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
            {
                throw new InvalidDataException($"Invalid packet length {length} (opcode 0x{opcode:X4}).");
            }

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

        if (_opcodes.TryGetOpcode("C_CHECK_VERSION", out ushort checkVersionCode) && opcode == checkVersionCode)
        {
            var req = CCheckVersionPacket.Decode(packet);
            string versions = string.Join(", ", req.Versions.Select(v => $"[{v.Index}]={v.Value}"));
            Console.WriteLine($"[Session {_sessionId}] Client versions: {versions}");

            ushort respCode = _opcodes.TryGetOpcode("S_CHECK_VERSION", out ushort sCode)
                ? sCode
                : OpcodeMap.DefaultSCheckVersion;

            await SendPacketAsync(new SCheckVersionPacket(true).Encode(respCode), ct);
            return;
        }

        if (_opcodes.TryGetOpcode("C_LOGIN_ARBITER", out ushort loginCode) && opcode == loginCode)
        {
            var login = CLoginArbiterPacket.Decode(packet);
            Console.WriteLine($"[Session {_sessionId}] Login request: account='{login.AccountName}', patch={login.PatchVersion}, lang={login.Language}, ticketLen={login.Ticket.Length}");

            if (_opcodes.TryGetOpcode("S_LOADING_SCREEN_CONTROL_INFO", out ushort loadingCode))
                await SendPacketAsync(new SLoadingScreenControlInfoPacket(false).Encode(loadingCode), ct);

            if (_opcodes.TryGetOpcode("S_REMAIN_PLAY_TIME", out ushort playTimeCode))
                await SendPacketAsync(new SRemainPlayTimePacket().Encode(playTimeCode), ct);

            if (_opcodes.TryGetOpcode("S_LOGIN_ARBITER", out ushort loginArbiterRespCode))
                await SendPacketAsync(new SLoginArbiterPacket(true).Encode(loginArbiterRespCode), ct);

            if (_opcodes.TryGetOpcode("S_LOGIN_ACCOUNT_INFO", out ushort accountInfoCode))
                await SendPacketAsync(new SLoginAccountInfoPacket(_config.ServerName, 1).Encode(accountInfoCode), ct);

            return;
        }

        if (_opcodes.TryGetOpcode("C_GET_USER_LIST", out ushort getUserListCode) && opcode == getUserListCode)
        {
            if (_opcodes.TryGetOpcode("S_GET_USER_LIST", out ushort sUserListCode))
            {
                await SendPacketAsync(new SGetUserListEmptyPacket().Encode(sUserListCode), ct);
            }
            return;
        }

        // Log first 32 bytes of unhandled packets for protocol discovery
        int previewLen = Math.Min(packet.Length, 32);
        Console.WriteLine($"[Session {_sessionId}] Unhandled payload preview: {Convert.ToHexString(packet.AsSpan(0, previewLen))}");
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
