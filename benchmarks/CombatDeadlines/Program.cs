// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Tera.Crypto;
using Tera.Database;
using Tera.Protocol;
using Tera.Protocol.Generated;

const int Zone = 9901;
const uint NpcTemplate = 501;
const uint Skill = 10100;
var store = new SqliteCharacterStore(args[0]);
int port = int.Parse(args[1]), instances = int.Parse(args[2]), rounds = int.Parse(args[3]);
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
CancellationToken ct = timeout.Token;
var peers = new List<Peer>();
try
{
    for (int i = 0; i < instances; i++)
    {
        string account = $"fixture{i}";
        int character = store.Create(new CharacterRecord
        {
            AccountName = account, Name = $"Timing{i}", Race = 0, Gender = 0, Class = 0,
            Appearance = new byte[8], Details = new byte[32], Shape = new byte[64]
        });
        store.UpdateLocation(character, Zone, 1000, 1000, 1000, 0);
        var peer = await Peer.Connect(port, ct);
        peers.Add(peer);
        await peer.Send(GameOpcode.C_LOGIN_ARBITER, writer =>
        {
            int name = writer.ReserveOffset();
            int ticket = writer.ReserveOffset();
            writer.WriteUInt16(1);
            writer.WriteUInt32(0);
            writer.WriteByte(0);
            writer.WriteUInt32(0);
            writer.WriteUInt32(115);
            writer.PatchOffsetHere(name);
            writer.WriteUtf16String(account);
            writer.PatchOffsetHere(ticket);
            writer.WriteByte(1);
        });
        await peer.ReadThrough(GameOpcode.S_LOGIN_ACCOUNT_INFO);
        await peer.Send(GameOpcode.C_SELECT_USER, writer => writer.WriteInt32(character));
        await peer.ReadThrough(GameOpcode.S_LOAD_TOPO);
        await peer.Send(GameOpcode.C_LOAD_TOPO_FIN);
        await peer.ReadThrough(GameOpcode.S_SPAWN_NPC, packet =>
        {
            var spawn = SSpawnNpcPacket.Decode(packet);
            if (spawn.TemplateId != NpcTemplate || spawn.HuntingZoneId != 9)
                throw new InvalidOperationException("Unexpected NPC in fixture");
            peer.Target = spawn.GameId;
            return true;
        });
    }

    if (peers.Select(peer => peer.Target).Distinct().Count() != instances)
        throw new InvalidOperationException("An NPC was shared between private instances");

    for (int round = 0; round < rounds; round++)
        await Task.WhenAll(peers.Select(Cast));
    if (peers.Any(peer => peer.NpcHits == 0))
        throw new InvalidOperationException("A private instance did not receive any NPC hits");
    Console.WriteLine($"Verified {rounds * instances} hits in {instances} private instances.");
}
finally
{
    foreach (var peer in peers)
        peer.Dispose();
}

async Task Cast(Peer peer)
{
    await peer.Send(new CStartSkillPacket
    {
        SkillId = (1UL << 28) | Skill,
        X = 1000, Y = 1000, Z = 1000, DestX = 1020, DestY = 1000, DestZ = 1000,
        Target = peer.Target
    }.Encode());
    ulong source = 0;
    await peer.ReadThrough(GameOpcode.S_EACH_SKILL_RESULT, packet =>
    {
        var hit = SEachSkillResultPacket.Decode(packet);
        if (hit.Source == peer.Target)
            return false;
        if (hit.Target != peer.Target || hit.Value <= 0)
            throw new InvalidOperationException("Unexpected target or damage across instances");
        source = hit.Source;
        return true;
    });
    await peer.ReadThrough(GameOpcode.S_ACTION_END, packet =>
        SActionEndPacket.Decode(packet).GameId == source);
}

sealed class Peer(TcpClient socket, TeraSessionCrypto crypto, CancellationToken ct) : IDisposable
{
    private readonly NetworkStream stream = socket.GetStream();
    public ulong Target { get; set; }
    public int NpcHits { get; private set; }
    private uint? npcAction;
    private bool npcActionHit;

    public static async Task<Peer> Connect(int port, CancellationToken ct)
    {
        var socket = new TcpClient { NoDelay = true };
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, port, ct);
            var stream = socket.GetStream();
            byte[] greeting = new byte[4];
            await stream.ReadExactlyAsync(greeting, ct);
            if (BinaryPrimitives.ReadUInt32LittleEndian(greeting) != 1)
                throw new InvalidOperationException("Unexpected handshake greeting");
            byte[] clientKey1 = RandomNumberGenerator.GetBytes(128);
            byte[] clientKey2 = RandomNumberGenerator.GetBytes(128);
            byte[] serverKey1 = new byte[128], serverKey2 = new byte[128];
            await stream.WriteAsync(clientKey1, ct);
            await stream.ReadExactlyAsync(serverKey1, ct);
            await stream.WriteAsync(clientKey2, ct);
            await stream.ReadExactlyAsync(serverKey2, ct);
            return new Peer(socket, TeraSessionCrypto.CreateClient(clientKey1, clientKey2, serverKey1, serverKey2), ct);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public Task Send(GameOpcode opcode, Action<PacketWriter>? write = null)
    {
        var writer = new PacketWriter((ushort)opcode);
        write?.Invoke(writer);
        return Send(writer.ToArray());
    }

    public async Task Send(byte[] packet)
    {
        crypto.Encrypt(packet);
        await stream.WriteAsync(packet, ct);
    }

    public async Task ReadThrough(GameOpcode expected, Func<byte[], bool>? accept = null)
    {
        byte[] header = new byte[4];
        while (true)
        {
            await stream.ReadExactlyAsync(header, ct);
            crypto.Decrypt(header);
            byte[] packet = new byte[BinaryPrimitives.ReadUInt16LittleEndian(header)];
            header.CopyTo(packet, 0);
            await stream.ReadExactlyAsync(packet.AsMemory(4), ct);
            crypto.Decrypt(packet.AsSpan(4));
            var opcode = (GameOpcode)new PacketReader(packet).Opcode;
            if (Target != 0)
                ObserveNpcAction(opcode, packet);
            if (opcode == expected && (accept?.Invoke(packet) ?? true))
                return;
        }
    }

    private void ObserveNpcAction(GameOpcode opcode, byte[] packet)
    {
        switch (opcode)
        {
            case GameOpcode.S_ACTION_STAGE:
                var stage = SActionStagePacket.Decode(packet);
                if (stage.GameId == Target)
                {
                    if (npcAction.HasValue)
                        throw new InvalidOperationException("NPC started a new action before the previous action ended");
                    npcAction = stage.ActionId;
                    npcActionHit = false;
                }
                break;
            case GameOpcode.S_EACH_SKILL_RESULT:
                var hit = SEachSkillResultPacket.Decode(packet);
                if (hit.Source == Target)
                {
                    if (!npcAction.HasValue || npcActionHit || hit.Value <= 0)
                        throw new InvalidOperationException("NPC hit was duplicated or outside its action");
                    npcActionHit = true;
                    NpcHits++;
                }
                break;
            case GameOpcode.S_ACTION_END:
                var end = SActionEndPacket.Decode(packet);
                if (end.GameId == Target)
                {
                    if (npcAction != end.ActionId || !npcActionHit)
                        throw new InvalidOperationException("NPC action ended before its hit");
                    npcAction = null;
                }
                break;
        }
    }

    public void Dispose() => socket.Dispose();
}
