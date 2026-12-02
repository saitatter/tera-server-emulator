// SPDX-License-Identifier: AGPL-3.0-only
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Tera.Database;
using Tera.Protocol.Generated;

static void Measure(string name, int count, Action run)
{
    for (int i = 0; i < Math.Min(count, 1000); i++) run();
    for (int sample = 0; sample < 5; sample++)
    {
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < count; i++) run();
        Console.WriteLine(FormattableString.Invariant($"{name},1,{count},{watch.Elapsed.TotalSeconds:R},0,0,0"));
    }
}

static void Codec<T>(string name, Func<byte[]> encode, Func<byte[], T> decode, int count)
{
    byte[] bytes = encode();
    Measure(name + "_encode", count, () => GC.KeepAlive(encode()));
    Measure(name + "_decode", count, () => GC.KeepAlive(decode(bytes)));
}

static async Task<byte[]> ReadFrame(NetworkStream stream)
{
    byte[] header = new byte[4];
    await stream.ReadExactlyAsync(header);
    int size = BinaryPrimitives.ReadUInt16LittleEndian(header);
    if (size < 4) throw new InvalidDataException();
    byte[] frame = new byte[size];
    header.CopyTo(frame, 0);
    await stream.ReadExactlyAsync(frame.AsMemory(4));
    return frame;
}

static async Task Serve(TcpClient client, int count)
{
    using (client)
    {
        client.NoDelay = true;
        var stream = client.GetStream();
        for (int i = 0; i < count + 100; i++)
        {
            var bytes = await ReadFrame(stream);
            await stream.WriteAsync(CWhisperPacket.Decode(bytes).Encode());
        }
    }
}

static async Task Network(int clients, int count)
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start(clients);
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var server = Task.Run(async () =>
    {
        var tasks = new List<Task>();
        for (int i = 0; i < clients; i++)
            tasks.Add(Serve(await listener.AcceptTcpClientAsync(), count));
        await Task.WhenAll(tasks);
    });
    var ready = new SemaphoreSlim(0);
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var tasks = Enumerable.Range(0, clients).Select(async _ =>
    {
        using var socket = new TcpClient { NoDelay = true };
        await socket.ConnectAsync(IPAddress.Loopback, port);
        var stream = socket.GetStream();
        byte[] packet = new CWhisperPacket { Target = "Player", Message = "Benchmark packet" }.Encode();
        for (int i = 0; i < 100; i++)
        {
            await stream.WriteAsync(packet);
            if (!(await ReadFrame(stream)).SequenceEqual(packet)) throw new InvalidDataException();
        }
        ready.Release();
        await gate.Task;
        double[] latencies = new double[count];
        for (int i = 0; i < count; i++)
        {
            long start = Stopwatch.GetTimestamp();
            await stream.WriteAsync(packet);
            var reply = await ReadFrame(stream);
            latencies[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            if (!reply.SequenceEqual(packet)) throw new InvalidDataException();
        }
        return latencies;
    }).ToArray();
    for (int i = 0; i < clients; i++) await ready.WaitAsync();
    var watch = Stopwatch.StartNew();
    gate.SetResult();
    var all = await Task.WhenAll(tasks);
    double elapsed = watch.Elapsed.TotalSeconds;
    await server;
    listener.Stop();
    var sorted = all.SelectMany(x => x).Order().ToArray();
    double Percentile(int p) => sorted[(sorted.Length * p + 99) / 100 - 1];
    Console.WriteLine(FormattableString.Invariant($"tcp_whisper,{clients},{clients * count},{elapsed:R},{Percentile(50):R},{Percentile(95):R},{Percentile(99):R}"));
}

var social = new CSocialPacket { Emote = 42, Unk = 0 };
Codec("social", social.Encode, b => CSocialPacket.Decode(b), 200_000);
var whisper = new CWhisperPacket { Target = "Player", Message = "Benchmark packet" };
Codec("whisper", whisper.Encode, b => CWhisperPacket.Decode(b), 200_000);
var friends = new SFriendListPacket
{
    Friends = Enumerable.Range(0, 32).Select(i => new FriendEntry { Id = (uint)i, Name = $"Player{i}" }).ToArray()
};
Codec("friends", friends.Encode, b => SFriendListPacket.Decode(b), 10_000);
string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
Directory.CreateDirectory(dir);
try
{
    var db = new SqliteCharacterStore(Path.Combine(dir, "bench.sqlite"));
    int id = db.Create(new CharacterRecord { AccountName = "bench", Name = "Bench", Appearance = new byte[8], Details = new byte[32], Shape = new byte[64] });
    int n = 0;
    Measure("sqlite_location", 1000, () => db.UpdateLocation(id, 5, ++n, 2, 3, 4));
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    Directory.Delete(dir, true);
}
foreach (int clients in new[] { 1, 16, 64, 256 }) await Network(clients, 500);
