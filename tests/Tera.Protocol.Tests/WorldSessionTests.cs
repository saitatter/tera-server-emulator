// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tera.Crypto;
using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol.Generated;
using Tera.Server;
using Tera.Server.Handlers;

namespace Tera.Protocol.Tests;

public sealed class WorldSessionTests
{
    [Fact]
    public async Task CharacterReservationSurvivesLoadingAndReleasesAfterDisconnect()
    {
        await using var host = new LoopbackGame();
        int character = host.CreateCharacter("First");
        var first = await host.ConnectAsync();
        var second = await host.ConnectAsync();

        await first.SendAsync(GameOpcode.C_GET_USER_LIST);
        Assert.DoesNotContain(GameOpcode.S_GET_USER_LIST, await first.BarrierAsync());
        await first.LoginAsync();
        await second.LoginAsync();

        await first.SelectAsync(character);
        await first.ReadThroughAsync(GameOpcode.S_LOAD_TOPO);
        Assert.Empty(host.Game.World.GetOnlineSessions());

        await second.SelectAsync(character);
        Assert.DoesNotContain(GameOpcode.S_SELECT_USER, await second.BarrierAsync());
        await second.SendAsync(GameOpcode.C_DELETE_USER, writer => writer.WriteInt32(character));
        var deletion = new PacketReader((await second.ReadThroughAsync(GameOpcode.S_DELETE_USER))[^1]);
        Assert.False(deletion.ReadBool());

        await first.FinishLoadingAsync();
        Assert.Single(host.Game.World.GetOnlineSessions());
        await first.SendAsync(GameOpcode.C_LOAD_TOPO_FIN);
        Assert.DoesNotContain(GameOpcode.S_SPAWN_ME, await first.BarrierAsync());

        await first.SendLocationAsync(17000f);
        await first.BarrierAsync();
        await first.DisconnectAsync();
        Assert.Empty(host.Game.World.GetOnlineSessions());
        Assert.Equal(17000f, host.Characters.GetById(character)!.X);

        await second.SelectAsync(character);
        await second.ReadThroughAsync(GameOpcode.S_LOAD_TOPO);
        await second.FinishLoadingAsync();
        Assert.Equal(17000f, Assert.Single(host.Game.World.GetOnlineSessions()).X);
    }

    [Fact]
    public async Task ZoneReloadSuppressesPeerUpdatesAndLobbyReturnCleansUpParty()
    {
        await using var host = new LoopbackGame();
        var first = await host.ConnectAsync();
        var second = await host.ConnectAsync();
        await first.EnterWorldAsync(host.CreateCharacter("First"));
        await second.EnterWorldAsync(host.CreateCharacter("Second"));
        await first.ReadThroughAsync(GameOpcode.S_SPAWN_USER);

        await first.ChatAsync("!party Second");
        await first.ReadThroughAsync(GameOpcode.S_CHAT);
        await second.ReadThroughAsync(GameOpcode.S_PARTY_MEMBER_LIST);

        await first.ChatAsync("!tp 5 17300 1253 -4410");
        await first.ReadThroughAsync(GameOpcode.S_LOAD_TOPO);
        await first.ReadThroughAsync(GameOpcode.S_CHAT);
        await second.ReadThroughAsync(GameOpcode.S_DESPAWN_USER);
        Assert.Equal("Second", Assert.Single(host.Game.World.GetOnlineSessions()).ActiveCharacter!.Name);

        await second.SendLocationAsync(17400f);
        await second.BarrierAsync();
        Assert.DoesNotContain(GameOpcode.S_USER_LOCATION, await first.BarrierAsync());
        await first.SendLocationAsync(19000f);
        await first.BarrierAsync();

        var finish = await first.FinishLoadingAsync();
        Assert.Contains(finish, packet => OpcodeOf(packet) == GameOpcode.S_SPAWN_USER);
        var firstSpawn = SSpawnUserPacket.Decode((await second.ReadThroughAsync(GameOpcode.S_SPAWN_USER))[^1]);
        Assert.Equal(17300f, firstSpawn.X);

        await first.SendLocationAsync(float.NaN);
        await first.BarrierAsync();
        Assert.DoesNotContain(GameOpcode.S_USER_LOCATION, await second.BarrierAsync());

        await first.SendAsync(GameOpcode.C_RETURN_TO_LOBBY);
        await first.ReadThroughAsync(GameOpcode.S_RETURN_TO_LOBBY);
        var peerPackets = await second.ReadThroughAsync(GameOpcode.S_LEAVE_PARTY);
        Assert.Contains(peerPackets, packet => OpcodeOf(packet) == GameOpcode.S_DESPAWN_USER);
        Assert.Equal("Second", Assert.Single(host.Game.World.GetOnlineSessions()).ActiveCharacter!.Name);
    }

    [Fact]
    public async Task CombatAndQuestRewardsPersistAndNearbyPlayersCanClaimLootOnce()
    {
        await using var host = new LoopbackGame(withMonster: true);
        var first = await host.ConnectAsync();
        var second = await host.ConnectAsync();
        int firstId = host.CreateCharacter("First");
        int secondId = host.CreateCharacter("Second");
        await first.EnterWorldAsync(firstId);
        await second.EnterWorldAsync(secondId);
        const uint questId = 9100;
        host.Quests.Accept(firstId, (int)questId, targetCount: 1);

        await first.SendAsync(GameOpcode.C_COMPLETE_QUEST, writer => writer.WriteUInt32(questId));
        Assert.DoesNotContain(GameOpcode.S_PLAYER_CHANGE_EXP, await first.BarrierAsync());

        const ulong skillId = 12345;
        await first.SendAsync(GameOpcode.C_NOTIMELINE_SKILL, writer => writer.WriteUInt64(skillId));
        var killPackets = await first.ReadThroughAsync(GameOpcode.S_SPAWN_DROPITEM);
        Assert.Contains(killPackets, packet => OpcodeOf(packet) == GameOpcode.S_EACH_SKILL_RESULT);
        Assert.Contains(killPackets, packet => OpcodeOf(packet) == GameOpcode.S_DESPAWN_NPC);
        var drop = SSpawnDropitemPacket.Decode(killPackets[^1]);
        Assert.Equal(InventoryHandlers.GoldItemId, drop.Item);
        var end = SActionEndPacket.Decode((await first.ReadThroughAsync(GameOpcode.S_ACTION_END))[^1]);
        Assert.Equal(skillId, end.SkillId);
        Assert.Equal(120L, host.Characters.GetById(firstId)!.Exp);

        await second.SendLocationAsync(17500f);
        await second.SendAsync(GameOpcode.C_TRY_LOOT_DROPITEM, writer => writer.WriteUInt64(drop.GameId));
        Assert.DoesNotContain(GameOpcode.S_DESPAWN_DROPITEM, await second.BarrierAsync());
        Assert.Equal(100000L, host.Characters.GetById(secondId)!.Money);

        await second.SendLocationAsync(16280f);
        await Task.WhenAll(
            first.SendAsync(GameOpcode.C_TRY_LOOT_DROPITEM, writer => writer.WriteUInt64(drop.GameId)),
            second.SendAsync(GameOpcode.C_TRY_LOOT_DROPITEM, writer => writer.WriteUInt64(drop.GameId)));
        await Task.WhenAll(first.BarrierAsync(), second.BarrierAsync());
        Assert.Equal(200000L + drop.Amount, host.Characters.GetById(firstId)!.Money + host.Characters.GetById(secondId)!.Money);

        await first.SendAsync(GameOpcode.C_COMPLETE_QUEST, writer => writer.WriteUInt32(questId));
        await first.BarrierAsync();
        Assert.True(host.Quests.Get(firstId, (int)questId)!.Completed);
        Assert.Equal(2, host.Characters.GetById(firstId)!.Level);
        Assert.Equal(200600L + drop.Amount, host.Characters.GetById(firstId)!.Money + host.Characters.GetById(secondId)!.Money);
    }

    [Fact]
    public async Task OpcodeOverridesReachHandlersAndEncryptedResponses()
    {
        await using var host = new LoopbackGame(withOpcodeOverrides: true);
        var client = await host.ConnectAsync();
        await client.LoginAsync();
        await client.SelectAsync(host.CreateCharacter("First"));
        await client.ReadThroughAsync(GameOpcode.S_LOAD_TOPO);
        var packets = await client.FinishLoadingAsync();
        Assert.Contains(packets, packet => new PacketReader(packet).Opcode == 25004);
        Assert.Single(host.Game.World.GetOnlineSessions());
    }

    private static GameOpcode OpcodeOf(byte[] packet) => (GameOpcode)new PacketReader(packet).Opcode;

    private sealed class LoopbackGame : IAsyncDisposable
    {
        private readonly DirectoryInfo _data = Directory.CreateTempSubdirectory("tera-session-");
        private readonly string _databasePath;
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(20));
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<LoopbackClient> _clients = [];
        private readonly OpcodeMap _opcodes;

        public GameServer Game { get; }
        public SqliteCharacterStore Characters { get; }
        public SqliteQuestStore Quests { get; }

        public LoopbackGame(bool withMonster = false, bool withOpcodeOverrides = false)
        {
            _databasePath = Path.Combine(_data.FullName, "test.db");
            GameDataCatalog catalog = GameDataCatalog.Empty;
            if (withMonster)
            {
                File.WriteAllText(Path.Combine(_data.FullName, "npcs.tsv"),
                    "hunting_zone_id\ttemplate_id\tshape_id\tlevel\tmax_hp\tscale\tvillager\tname\n9000\t1\t1\t1\t100\t1\t0\tTest monster\n");
                File.WriteAllText(Path.Combine(_data.FullName, "spawns.tsv"),
                    "continent_id\thunting_zone_id\ttemplate_id\tx\ty\tz\n5\t9000\t1\t16300\t1253\t-4410\n");
                catalog = GameDataCatalog.LoadFromDirectory(_data.FullName);
            }
            string mapPath = Path.Combine(_data.FullName, "opcodes.map");
            if (withOpcodeOverrides)
            {
                File.WriteAllText(mapPath, """
                    C_LOGIN_ARBITER = 25001
                    S_LOGIN_ACCOUNT_INFO = 25002
                    C_LOAD_TOPO_FIN = 25003
                    S_SPAWN_ME = 25004
                    """);
            }
            _opcodes = withOpcodeOverrides ? OpcodeMap.LoadFromFile(mapPath) : OpcodeMap.CreateDefault();
            Game = new GameServer(new ServerConfig { DatabasePath = _databasePath }, _opcodes, catalog);
            Characters = new SqliteCharacterStore(_databasePath);
            Quests = new SqliteQuestStore(_databasePath);
            _listener.Start();
        }

        public int CreateCharacter(string name) => Characters.Create(new CharacterRecord
        {
            AccountName = "test",
            Name = name,
            Gender = 0,
            Race = 3,
            Class = 4,
            Appearance = new byte[8],
            Details = new byte[32],
            Shape = new byte[64]
        });

        public async Task<LoopbackClient> ConnectAsync()
        {
            var client = new TcpClient { NoDelay = true };
            var endpoint = (IPEndPoint)_listener.LocalEndpoint;
            await client.ConnectAsync(endpoint.Address, endpoint.Port, _timeout.Token);
            TcpClient accepted = await _listener.AcceptTcpClientAsync(_timeout.Token);
            accepted.NoDelay = true;
            var serverTask = Game.CreateSession(_clients.Count + 1, accepted).RunAsync(_timeout.Token);
            var connection = new LoopbackClient(client, serverTask, _opcodes, _timeout.Token);
            _clients.Add(connection);
            await connection.HandshakeAsync();
            return connection;
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            await _timeout.CancelAsync();
            await Task.WhenAll(_clients.Select(c => c.DisconnectAsync()));
            _timeout.Dispose();
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = _databasePath,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString());
            SqliteConnection.ClearPool(connection);
            _data.Delete(recursive: true);
        }
    }

    private sealed class LoopbackClient(TcpClient tcp, Task serverTask, OpcodeMap opcodes, CancellationToken ct)
    {
        private readonly NetworkStream _stream = tcp.GetStream();
        private TeraSessionCrypto _crypto = null!;

        public async Task HandshakeAsync()
        {
            byte[] greeting = new byte[4];
            await _stream.ReadExactlyAsync(greeting, ct);
            Assert.Equal(new byte[] { 1, 0, 0, 0 }, greeting);
            byte[] clientKey1 = RandomNumberGenerator.GetBytes(KeyUtils.KeySize);
            byte[] clientKey2 = RandomNumberGenerator.GetBytes(KeyUtils.KeySize);
            byte[] serverKey1 = new byte[KeyUtils.KeySize];
            byte[] serverKey2 = new byte[KeyUtils.KeySize];
            await _stream.WriteAsync(clientKey1, ct);
            await _stream.ReadExactlyAsync(serverKey1, ct);
            await _stream.WriteAsync(clientKey2, ct);
            await _stream.ReadExactlyAsync(serverKey2, ct);
            _crypto = TeraSessionCrypto.CreateClient(clientKey1, clientKey2, serverKey1, serverKey2);
        }

        public async Task LoginAsync()
        {
            await SendAsync(GameOpcode.C_LOGIN_ARBITER, writer =>
            {
                int name = writer.ReserveOffset();
                int ticket = writer.ReserveOffset();
                writer.WriteUInt16(1);
                writer.WriteUInt32(0);
                writer.WriteByte(0);
                writer.WriteUInt32(0);
                writer.WriteUInt32(115);
                writer.PatchOffsetHere(name);
                writer.WriteUtf16String("test");
                writer.PatchOffsetHere(ticket);
                writer.WriteByte(1);
            });
            await ReadThroughAsync(GameOpcode.S_LOGIN_ACCOUNT_INFO);
        }

        public Task SelectAsync(int characterId) => SendAsync(GameOpcode.C_SELECT_USER, writer => writer.WriteInt32(characterId));

        public async Task EnterWorldAsync(int characterId)
        {
            await LoginAsync();
            await SelectAsync(characterId);
            await ReadThroughAsync(GameOpcode.S_LOAD_TOPO);
            await FinishLoadingAsync();
        }

        public async Task<IReadOnlyList<byte[]>> FinishLoadingAsync()
        {
            await SendAsync(GameOpcode.C_LOAD_TOPO_FIN);
            var packets = await ReadThroughAsync(GameOpcode.S_CHAT);
            Assert.Contains(packets, packet => new PacketReader(packet).Opcode == WireOpcode(GameOpcode.S_SPAWN_ME));
            return packets;
        }

        public Task SendLocationAsync(float x) => SendAsync(GameOpcode.C_PLAYER_LOCATION, writer =>
        {
            writer.WriteSingle(x);
            writer.WriteSingle(1253f);
            writer.WriteSingle(-4410f);
            writer.WriteInt16(0);
            writer.WriteInt16(0);
            writer.WriteSingle(x);
            writer.WriteSingle(1253f);
            writer.WriteSingle(-4410f);
            writer.WriteInt32(0);
            writer.WriteUInt16(0);
            writer.WriteByte(0);
        });

        public Task ChatAsync(string message) => SendAsync(GameOpcode.C_CHAT, writer =>
        {
            int offset = writer.ReserveOffset();
            writer.WriteUInt32(0);
            writer.PatchOffsetHere(offset);
            writer.WriteUtf16String(message);
        });

        public async Task<GameOpcode[]> BarrierAsync()
        {
            await SendAsync(GameOpcode.C_REQUEST_GAMESTAT_PING);
            return (await ReadThroughAsync(GameOpcode.S_RESPONSE_GAMESTAT_PONG)).Select(OpcodeOf).ToArray();
        }

        public async Task SendAsync(GameOpcode opcode, Action<PacketWriter>? fill = null)
        {
            var writer = new PacketWriter(WireOpcode(opcode));
            fill?.Invoke(writer);
            byte[] packet = writer.ToArray();
            _crypto.Encrypt(packet);
            await _stream.WriteAsync(packet, ct);
        }

        public async Task<IReadOnlyList<byte[]>> ReadThroughAsync(GameOpcode opcode)
        {
            var packets = new List<byte[]>();
            do
            {
                byte[] header = new byte[PacketReader.HeaderSize];
                await _stream.ReadExactlyAsync(header, ct);
                _crypto.Decrypt(header);
                byte[] packet = new byte[BinaryPrimitives.ReadUInt16LittleEndian(header)];
                header.CopyTo(packet, 0);
                await _stream.ReadExactlyAsync(packet.AsMemory(header.Length), ct);
                _crypto.Decrypt(packet.AsSpan(header.Length));
                packets.Add(packet);
            }
            while (new PacketReader(packets[^1]).Opcode != WireOpcode(opcode));

            return packets;
        }

        public Task DisconnectAsync()
        {
            tcp.Dispose();
            return serverTask;
        }

        private ushort WireOpcode(GameOpcode opcode) =>
            opcodes.TryGetOpcode(opcode.ToString(), out ushort code) ? code : throw new InvalidOperationException($"Missing opcode {opcode}.");
    }
}
