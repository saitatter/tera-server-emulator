// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tera.Crypto;
using Tera.Database;
using Tera.DataCenter;
using Tera.Protocol.Generated;
using Tera.Protocol.Packets;
using Tera.Server;
using Tera.Server.Handlers;

namespace Tera.Protocol.Tests;

public sealed partial class WorldSessionTests
{
    private static GameOpcode OpcodeOf(byte[] packet) => (GameOpcode)new PacketReader(packet).Opcode;

    private static void AssertQuestMarker(byte[] packet, int huntingZoneId, int templateId, float x)
    {
        var reader = new PacketReader(packet);
        Assert.Equal(1, reader.ReadUInt16());
        int questOffset = reader.ReadUInt16();
        reader.Position = questOffset + 4;
        Assert.Equal(1, reader.ReadUInt16());
        int markerOffset = reader.ReadUInt16();
        reader.Position = markerOffset + 4;
        Assert.Equal(x, reader.ReadSingle());
        reader.ReadSingle();
        reader.ReadSingle();
        Assert.Equal(huntingZoneId, reader.ReadInt32());
        Assert.Equal(templateId, reader.ReadInt32());
        Assert.Equal(5, reader.ReadInt32());
    }

    private sealed class LoopbackGame : IAsyncDisposable
    {
        private readonly DirectoryInfo _data = Directory.CreateTempSubdirectory("tera-session-");
        private readonly string _databasePath;
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(20));
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<LoopbackClient> _clients = [];
        private readonly OpcodeMap _opcodes;
        private readonly Task _simulation;

        public GameServer Game { get; }
        public SqliteCharacterStore Characters { get; }
        public SqliteQuestStore Quests { get; }
        public SqliteInventoryStore Inventory { get; }

        public LoopbackGame(bool withMonster = false, bool withOpcodeOverrides = false, int monsterHp = 100,
            int respawnDelayMs = 15_000, bool withWork = false, PlayerSkillInfo[]? playerSkills = null,
            bool withCollection = false, bool withEventChain = false, GameplayRules? gameplay = null,
            bool withAmbientCritter = false, bool withDeliveryPhase = false, bool withCompoundKill = false,
            NpcPerception? monsterPerception = null)
        {
            _databasePath = Path.Combine(_data.FullName, "test.db");
            GameDataCatalog catalog = GameDataCatalog.Empty;
            if (withMonster)
            {
                string extraNpcs = withEventChain
                    ? "9000\t99\t1\t1\t50\t1\t0\tDynamic Event Mob\n"
                    : "";
                if (withAmbientCritter)
                    extraNpcs += "9000\t20\t1\t1\t100\t1\t0\tPassive critter\n9000\t21\t1\t1\t100\t1\t1\tAmbient villager\n";
                if (withCompoundKill)
                    extraNpcs += "9000\t2\t1\t1\t100\t1\t0\tOther monster\n";
                if (withWork)
                    extraNpcs += "9000\t22\t1\t1\t100\t1\t1\tWork object visual\n";
                if (withWork && !withEventChain)
                    extraNpcs += "9000\t99\t1\t1\t50\t1\t0\tWork spawned mob\n";
                if (withDeliveryPhase)
                    extraNpcs += "599\t116\t1\t1\t100\t1\t1\tDelivery NPC\n599\t122\t1\t1\t100\t1\t1\tEarlier NPC\n";
                File.WriteAllText(Path.Combine(_data.FullName, "npcs.tsv"),
                    $"hunting_zone_id\ttemplate_id\tshape_id\tlevel\tmax_hp\tscale\tvillager\tname\n9000\t1\t1\t1\t{monsterHp}\t1\t0\tTest monster\n9000\t3\t1\t1\t100\t1\t1\tTest guide\n{extraNpcs}");
                File.WriteAllText(Path.Combine(_data.FullName, "spawns.tsv"),
                    "continent_id\thunting_zone_id\ttemplate_id\tx\ty\tz\n5\t9000\t1\t16300\t1253\t-4410\n5\t9000\t3\t16350\t1253\t-4410\n"
                    + (withCompoundKill ? "5\t9000\t1\t16370\t1253\t-4410\n5\t9000\t2\t16420\t1253\t-4410\n" : "")
                    + (withDeliveryPhase ? "5\t599\t116\t16340\t1253\t-4410\n5\t599\t122\t16310\t1253\t-4410\n" : ""));
                if (withAmbientCritter)
                {
                    AmbientNpcPlacement[] ambient =
                    [
                        new(new(5, 9000, 20, 16290, 1300, -4393), 123, []),
                        new(new(5, 9000, 21, 16310, 1253, -4410), 321, [])
                    ];
                    File.WriteAllText(Path.Combine(_data.FullName, "ambient_npcs.json"), JsonSerializer.Serialize(ambient));
                }
                QuestNpc guide = new(9000, 3);
                List<QuestTemplateInfo> quests =
                [
                    new(9100, null,
                    [
                        new(7, 9, QuestTaskKind.Kill, [new([new QuestNpc(9000, 1)], 1)], null) { ShareKills = true },
                        new(9, null, QuestTaskKind.VisitNpc, [new([guide], 1)], new QuestPosition(5, 16350f, 1253f, -4410f))
                    ]),
                    new(9101, null, [new(1, null, QuestTaskKind.Kill, [new([new QuestNpc(9000, 2)], 1)], null)])
                ];
                if (withCompoundKill)
                    quests.Add(new(9105, guide,
                    [
                        new(1, null, QuestTaskKind.Kill,
                        [
                            new([new QuestNpc(9000, 1)], 1),
                            new([new QuestNpc(9000, 2)], 1)
                        ], null)
                    ]));
                if (withDeliveryPhase)
                {
                    QuestNpc receiver = new(599, 116);
                    quests.Add(new(59902, null,
                    [
                        new(8, 9, QuestTaskKind.DeliverItem, [new([receiver], 1, ItemId: 81253)], null)
                            { ConsumedItems = [new(81253, 1)] },
                        new(9, null, QuestTaskKind.VisitNpc, [new([guide], 1)], null)
                    ]) { IsMission = true });
                }
                if (withWork)
                {
                    quests.Add(new(9102, guide,
                    [
                        new(1, 2, QuestTaskKind.VisitNpc, [new([guide], 1)], null),
                        new(2, 3, QuestTaskKind.WorkObject, [new([], 1, 81234)], null),
                        new(3, null, QuestTaskKind.DeliverWorkSample, [new([guide], 1)], null)
                    ]) { IsMission = true });
                    QuestWorkObject[] work =
                    [
                        new(81234, 9102, 2, 2, 10, [new QuestPosition(5, 17000f, 1253f, -4410f)])
                        {
                            StartScriptId = 900001,
                            EndScriptId = 900002
                        }
                    ];
                    File.WriteAllText(Path.Combine(_data.FullName, "work_objects.json"), JsonSerializer.Serialize(work));
                    AchievementTemplate[] achievements = [new(101, "common", 9102), new(102, "Lancer", 9102)];
                    File.WriteAllText(Path.Combine(_data.FullName, "achievements.json"), JsonSerializer.Serialize(achievements));
                    ShopCatalogItem[] shopItems = [new(60261, "Riding Skill: Night Mare", "Mounts", "skillbook", "StyleShop", 1, 0, 3, "Icon.Mount", "Summons Night Mare.")];
                    File.WriteAllText(Path.Combine(_data.FullName, "shop_items.json"), JsonSerializer.Serialize(shopItems));
                    ItemUseInfo[] itemUse = [new(60261, "Riding Skill: Night Mare", "skillbook", "SKILLBOOK", 14100062, 161)];
                    File.WriteAllText(Path.Combine(_data.FullName, "item_use.json"), JsonSerializer.Serialize(itemUse));
                }
                if (withCollection)
                {
                    quests.Add(new(9103, null,
                    [
                        new(6, 7, QuestTaskKind.Gather, [new([], 1, CollectionId: 402, ItemId: 81251)], new(5, 17000, 1253, -4410))
                            { GrantedItems = [new(81251, 1)], RestoredItems = [new(81252, 1), new(81255, 1)] },
                        new(7, 8, QuestTaskKind.UseItem, [new([], 1, ItemId: 81252)], null)
                            { ConsumedItems = [new(81251, 1), new(81255, 1)], GrantedItems = [new(81253, 1)] },
                        new(8, 9, QuestTaskKind.DeliverItem, [new([guide], 1, ItemId: 81253)], null)
                            { DialogTextId = 7, ConsumedItems = [new(81252, 1), new(81253, 1)] },
                        new(9, 10, QuestTaskKind.WorkObject, [new([], 1, 81813)], null),
                        new(10, null, QuestTaskKind.VisitNpc, [new([new QuestNpc(827, 100)], 1)], new(9827, -12142, -27790, -4393))
                    ]));
                    quests.Add(new(9104, null,
                    [
                        new(1, 2, QuestTaskKind.ReachArea, [new([], 1, TerritoryId: 82700501)], new(9827, -13900, -22100, -3470))
                        {
                            Area = new QuestArea(9827, 82700501,
                            [
                                new(9827, -14000, -22200, -3470), new(9827, -13800, -22200, -3470),
                                new(9827, -13800, -22000, -3470), new(9827, -14000, -22000, -3470)
                            ], -3700, -3200)
                        },
                        new(2, null, QuestTaskKind.VisitNpc, [new([guide], 1)], null)
                    ]));
                    QuestWorkObject[] work = [new(81813, 9103, 9, 9, 10, [new(5, 16350, 1253, -4410)])];
                    QuestCollection[] collections = [new(402, [new(5, 17000, 1253, -4410)])];
                    VillagerDialogue[] dialogue = [new(9000, 3, 1)];
                    File.WriteAllText(Path.Combine(_data.FullName, "work_objects.json"), JsonSerializer.Serialize(work));
                    File.WriteAllText(Path.Combine(_data.FullName, "quest_collections.json"), JsonSerializer.Serialize(collections));
                    File.WriteAllText(Path.Combine(_data.FullName, "villager_dialogues.json"), JsonSerializer.Serialize(dialogue));
                }
                if (withEventChain)
                {
                    QuestNpc dynamicMob = new(9000, 99);
                    quests.Add(new(9200, guide,
                    [
                        new(1, null, QuestTaskKind.VisitNpc, [new([guide], 1)], new(5, 16350f, 1253f, -4410f))
                    ])
                    {
                        Title = "Event Chain Starter",
                        Rewards = [new(31, 57, [new(130001, 2), new(130002, 1, CharacterClass: 999)])]
                    });
                    quests.Add(new(9201, null,
                    [
                        new(1, 2, QuestTaskKind.Movie, [], null) { MovieId = 80001 },
                        new(2, 3, QuestTaskKind.Teleport, [], null) { Destination = new(5, 16400f, 1253f, -4410f) },
                        new(3, 4, QuestTaskKind.Kill, [new([dynamicMob], 1)], new(5, 16400f, 1253f, -4410f))
                        {
                            EncounterSpawns =
                            [
                                new(dynamicMob, new(5, 16400f, 1253f, -4410f), DelayMs: 250, Boss: true),
                                new(dynamicMob, new(5, 16500f, 1253f, -4410f), DelayMs: 250)
                            ]
                        },
                        new(4, null, QuestTaskKind.Unsupported, [], null)
                    ]) { RequiredQuestId = 9200, Title = "Auto-Chained Event Quest" });
                    quests.Add(new(9202, null, [new(1, null, QuestTaskKind.VisitNpc, [new([guide], 1)], null)])
                    {
                        RequiredQuestId = 9200,
                        StartArea = new(5, 987654,
                        [
                            new(5, 16650, 1210, -4410), new(5, 16750, 1210, -4410),
                            new(5, 16750, 1290, -4410), new(5, 16650, 1290, -4410)
                        ], -4450, -4350)
                    });
                }
                File.WriteAllText(Path.Combine(_data.FullName, "quests.json"), JsonSerializer.Serialize(quests));
                catalog = GameDataCatalog.LoadFromDirectory(_data.FullName);
                var content = new WorldContent
                {
                    NpcPhases =
                    [
                        ..(withWork ? new NpcPhaseContent[] { new(new(9000, 22), new(9102, 2), new(9102, 3)) } : []),
                        ..(withDeliveryPhase ? new NpcPhaseContent[]
                        {
                            new(new(599, 116), new(59902, 8)),
                            new(new(599, 122), Hide: new(59902, 8))
                        } : [])
                    ],
                    NpcPlacements = withWork ? [new(5, 9000, 22, 16995, 1253, -4410)] : [],
                    NpcPerceptions = monsterPerception is null ? [] : [new(new(9000, 1), monsterPerception)],
                    WorkVisuals = withWork ? [new(81234, new(9000, 22))] : [],
                    WorkEffects = withCollection
                        ? [new(81813, 9103, 9, 9) { TeleportId = 5990200, DepartureScriptId = 900003 }]
                        : withWork ?
                        [
                            new(81234, 9102, 2, 2)
                            {
                                GrantItems = [new(130031, 1)],
                                Outcomes = [new(1f)
                                {
                                    Spawns = [new(new(9000, 99), 1, 25f, 25f)],
                                    Abnormalities = [new(920004, 200f)]
                                }]
                            }
                        ] : [],
                    Teleports = withCollection ? [new(5990200, 9827, new(9827, -12142, -27790, -4393), Heading: 16384)] : []
                };
                string contentPath = Path.Combine(_data.FullName, "world_content.json");
                using (var file = File.Create(contentPath))
                    content.Write(file);
                catalog.ApplyWorldContent(WorldContent.Load(contentPath));
            }
            if (playerSkills is not null)
            {
                if (!withMonster)
                    catalog = new GameDataCatalog();
                catalog.SetPlayerSkills(playerSkills);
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
            Game = new GameServer(new ServerConfig
            {
                DatabasePath = _databasePath, NpcRespawnDelayMs = respawnDelayMs,
                SoloZoneIds = withEventChain ? new HashSet<int> { 5 } : new HashSet<int>(),
                Gameplay = gameplay ?? GameplayRules.Default
            }, _opcodes, catalog);
            Characters = new SqliteCharacterStore(_databasePath);
            Quests = new SqliteQuestStore(_databasePath);
            Inventory = new SqliteInventoryStore(_databasePath);
            _listener.Start();
            _simulation = Game.RunSimulationAsync(_timeout.Token);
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
            await _simulation;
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

        public async Task<IReadOnlyList<byte[]>> EnterWorldAsync(int characterId)
        {
            await LoginAsync();
            await SelectAsync(characterId);
            await ReadThroughAsync(GameOpcode.S_LOAD_TOPO);
            return await FinishLoadingAsync();
        }

        public async Task<IReadOnlyList<byte[]>> FinishLoadingAsync()
        {
            await SendAsync(GameOpcode.C_LOAD_TOPO_FIN);
            var packets = await ReadThroughAsync(GameOpcode.S_CHAT);
            Assert.Contains(packets, packet => new PacketReader(packet).Opcode == WireOpcode(GameOpcode.S_SPAWN_ME));
            return packets;
        }

        public Task SendLocationAsync(float x, float y = 1253f, float z = -4410f) => SendAsync(GameOpcode.C_PLAYER_LOCATION, writer =>
        {
            writer.WriteSingle(x);
            writer.WriteSingle(y);
            writer.WriteSingle(z);
            writer.WriteInt16(0);
            writer.WriteInt16(0);
            writer.WriteSingle(x);
            writer.WriteSingle(y);
            writer.WriteSingle(z);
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

        public Task CastAtAsync(ulong target, float x) => SendAsync(new CStartSkillPacket
        {
            SkillId = 12345, Target = target, X = x, Y = 1253f, Z = -4410f,
            DestX = x, DestY = 1253f, DestZ = -4410f
        }.Encode());

        public async Task<GameOpcode[]> BarrierAsync()
        {
            await SendAsync(GameOpcode.C_REQUEST_GAMESTAT_PING);
            return (await ReadThroughAsync(GameOpcode.S_RESPONSE_GAMESTAT_PONG)).Select(OpcodeOf).ToArray();
        }

        public async Task SendAsync(GameOpcode opcode, Action<PacketWriter>? fill = null)
        {
            var writer = new PacketWriter(WireOpcode(opcode));
            fill?.Invoke(writer);
            await SendAsync(writer.ToArray());
        }

        public async Task SendAsync(byte[] packet)
        {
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
