// SPDX-License-Identifier: AGPL-3.0-only

using System.Text;
using Tera.Crypto;

namespace Tera.Crypto.Tests;

public sealed class TeraCryptoTests
{
    [Theory]
    [InlineData("", "F96CEA198AD1DD5617AC084A3D92C6107708C0EF")]
    [InlineData("abc", "0164B8A914CD2A5E74C4F7FF082C4D97F1EDF880")]
    [InlineData("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq", "D2516EE1ACFA5BAF33DFC1C471E438449EF134C8")]
    public void Sha0_MatchesFips180TestVectors(string input, string expectedHex)
    {
        byte[] digest = Sha0.ComputeBigEndian(Encoding.ASCII.GetBytes(input));
        Assert.Equal(expectedHex, Convert.ToHexString(digest));
    }

    [Fact]
    public void ShiftKey_LeftAndRightAreInverses()
    {
        byte[] original = new byte[KeyUtils.KeySize];
        for (int i = 0; i < original.Length; i++) original[i] = (byte)i;

        byte[] shifted = new byte[KeyUtils.KeySize];
        byte[] restored = new byte[KeyUtils.KeySize];

        KeyUtils.ShiftKey(original, shifted, 67, shiftRight: true);
        KeyUtils.ShiftKey(shifted, restored, 67, shiftRight: false);

        Assert.Equal(original, restored);
    }

    [Fact]
    public void TeraCryptor_ChunkedApplicationMatchesSingleCall()
    {
        byte[] key = new byte[KeyUtils.KeySize];
        for (int i = 0; i < key.Length; i++) key[i] = (byte)(i * 7 + 3);

        byte[] plain = new byte[513];
        for (int i = 0; i < plain.Length; i++) plain[i] = (byte)(i & 0xFF);

        byte[] single = (byte[])plain.Clone();
        var c1 = new TeraCryptor(key);
        c1.Apply(single);

        byte[] chunked = (byte[])plain.Clone();
        var c2 = new TeraCryptor(key);
        int[] chunks = [1, 2, 3, 5, 7, 13, 64, 100, 318];
        int offset = 0;
        foreach (int size in chunks)
        {
            c2.Apply(chunked.AsSpan(offset, size));
            offset += size;
        }
        Assert.Equal(plain.Length, offset);
        Assert.Equal(single, chunked);

        // Decrypting with a fresh cryptor restores plaintext
        var c3 = new TeraCryptor(key);
        c3.Apply(single);
        Assert.Equal(plain, single);
    }

    [Fact]
    public void TeraCryptor_MatchesKnownPikeKeystreamVectors()
    {
        byte[] key = new byte[KeyUtils.KeySize];
        Array.Fill(key, (byte)0x12);

        var cryptor = new TeraCryptor(key);

        byte[] block1 = new byte[32];
        Array.Fill(block1, (byte)0xCE);
        cryptor.Apply(block1);
        Assert.Equal("1B429BB891E2A631190550A609D2A815DDB58D0866CE2D7BB3894246C4C26D0D", Convert.ToHexString(block1));

        byte[] block2 = new byte[32];
        cryptor.Apply(block2);
        Assert.Equal("1EB1321C0CB111044A7264336DC9521C8C18BBE6B5AF4EE227CCE206990D60EF", Convert.ToHexString(block2));
    }

    [Fact]
    public void TeraSessionCrypto_ClientServerBidirectionalRoundtrip()
    {
        var rng = new Random(11502);
        byte[] ck1 = new byte[KeyUtils.KeySize];
        byte[] ck2 = new byte[KeyUtils.KeySize];
        byte[] sk1 = new byte[KeyUtils.KeySize];
        byte[] sk2 = new byte[KeyUtils.KeySize];
        rng.NextBytes(ck1);
        rng.NextBytes(ck2);
        rng.NextBytes(sk1);
        rng.NextBytes(sk2);

        var server = TeraSessionCrypto.CreateServer(ck1, ck2, sk1, sk2);
        var client = TeraSessionCrypto.CreateClient(ck1, ck2, sk1, sk2);

        byte[] c2sOriginal = Encoding.UTF8.GetBytes("C_CHECK_VERSION payload 115.02");
        byte[] c2sWire = (byte[])c2sOriginal.Clone();
        client.Encrypt(c2sWire);
        Assert.NotEqual(c2sOriginal, c2sWire);
        server.Decrypt(c2sWire);
        Assert.Equal(c2sOriginal, c2sWire);

        byte[] s2cOriginal = Encoding.UTF8.GetBytes("S_CHECK_VERSION ok!");
        byte[] s2cWire = (byte[])s2cOriginal.Clone();
        server.Encrypt(s2cWire);
        Assert.NotEqual(s2cOriginal, s2cWire);
        client.Decrypt(s2cWire);
        Assert.Equal(s2cOriginal, s2cWire);
    }
}
