// SPDX-License-Identifier: AGPL-3.0-only
using System.Diagnostics;
using Tera.Crypto;

static void Measure(string name, int size, int count, Action run)
{
    for (int i = 0; i < Math.Min(count, 2000); i++) run();
    for (int sample = 0; sample < 7; sample++)
    {
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < count; i++) run();
        Console.WriteLine(FormattableString.Invariant($"{name},{size},{count},{watch.Elapsed.TotalSeconds:R}"));
    }
}

byte[] key = Enumerable.Repeat((byte)0x12, 128).ToArray();
byte[] golden = new byte[64];
golden.AsSpan(0, 32).Fill(0xce);
new TeraCryptor(key).Apply(golden);
if (!golden.AsSpan(0, 4).SequenceEqual(new byte[] { 0x1b, 0x42, 0x9b, 0xb8 }))
    throw new Exception("Pike golden vector mismatch");

Measure("pike_init", 0, 1000, () => GC.KeepAlive(new TeraCryptor(key)));
foreach (int size in new[] { 64, 256, 1500, 16384, 1048576 })
{
    var cipher = new TeraCryptor(key);
    byte[] data = Enumerable.Repeat((byte)0xce, size).ToArray();
    Measure("pike_apply", size, Math.Max(32, 32 * 1024 * 1024 / size), () => cipher.Apply(data));
    GC.KeepAlive(data);
}
