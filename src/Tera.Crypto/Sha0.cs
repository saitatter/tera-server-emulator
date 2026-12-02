// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Numerics;

namespace Tera.Crypto;

/// <summary>
/// Clean-room implementation of SHA-0 (FIPS 180, pre-SHA-1 without the 1-bit message schedule rotation),
/// used by TERA's stream cipher key expansion.
/// </summary>
public static class Sha0
{
    public const int HashSizeBytes = 20;

    private const uint H0 = 0x67452301;
    private const uint H1 = 0xEFCDAB89;
    private const uint H2 = 0x98BADCFE;
    private const uint H3 = 0x10325476;
    private const uint H4 = 0xC3D2E1F0;

    /// <summary>
    /// Computes the SHA-0 digest of <paramref name="data"/> and writes the 5 state words
    /// in little-endian byte order into <paramref name="destination"/> (matching TERA's key expansion).
    /// </summary>
    public static void ComputeLittleEndian(ReadOnlySpan<byte> data, Span<byte> destination)
    {
        if (destination.Length < HashSizeBytes)
        {
            throw new ArgumentException($"Destination must be at least {HashSizeBytes} bytes.", nameof(destination));
        }

        Span<uint> state = stackalloc uint[5];
        ComputeWords(data, state);

        for (int i = 0; i < 5; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(i * 4, 4), state[i]);
        }
    }

    /// <summary>
    /// Computes the standard big-endian SHA-0 digest of <paramref name="data"/>.
    /// </summary>
    public static byte[] ComputeBigEndian(ReadOnlySpan<byte> data)
    {
        Span<uint> state = stackalloc uint[5];
        ComputeWords(data, state);

        byte[] result = new byte[HashSizeBytes];
        for (int i = 0; i < 5; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(i * 4, 4), state[i]);
        }
        return result;
    }

    private static void ComputeWords(ReadOnlySpan<byte> data, Span<uint> state)
    {
        state[0] = H0;
        state[1] = H1;
        state[2] = H2;
        state[3] = H3;
        state[4] = H4;

        Span<uint> w = stackalloc uint[80];

        int offset = 0;
        while (data.Length - offset >= 64)
        {
            ProcessBlock(data.Slice(offset, 64), state, w);
            offset += 64;
        }

        // Padding: 0x80 followed by zeroes, then 64-bit big-endian bit length
        Span<byte> tail = stackalloc byte[128];
        tail.Clear();

        int remaining = data.Length - offset;
        data.Slice(offset, remaining).CopyTo(tail);
        tail[remaining] = 0x80;

        int paddedLength = remaining < 56 ? 64 : 128;
        ulong bitLength = (ulong)data.Length * 8UL;
        BinaryPrimitives.WriteUInt64BigEndian(tail.Slice(paddedLength - 8, 8), bitLength);

        ProcessBlock(tail.Slice(0, 64), state, w);
        if (paddedLength == 128)
        {
            ProcessBlock(tail.Slice(64, 64), state, w);
        }
    }

    private static void ProcessBlock(ReadOnlySpan<byte> block, Span<uint> state, Span<uint> w)
    {
        for (int t = 0; t < 16; t++)
        {
            w[t] = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(t * 4, 4));
        }

        // SHA-0: no BitOperations.RotateLeft(..., 1) here (that was added in SHA-1)
        for (int t = 16; t < 80; t++)
        {
            w[t] = w[t - 3] ^ w[t - 8] ^ w[t - 14] ^ w[t - 16];
        }

        uint a = state[0];
        uint b = state[1];
        uint c = state[2];
        uint d = state[3];
        uint e = state[4];

        for (int t = 0; t < 20; t++)
        {
            uint temp = unchecked(BitOperations.RotateLeft(a, 5) + (d ^ (b & (c ^ d))) + e + 0x5A827999u + w[t]);
            e = d;
            d = c;
            c = BitOperations.RotateLeft(b, 30);
            b = a;
            a = temp;
        }

        for (int t = 20; t < 40; t++)
        {
            uint temp = unchecked(BitOperations.RotateLeft(a, 5) + (b ^ c ^ d) + e + 0x6ED9EBA1u + w[t]);
            e = d;
            d = c;
            c = BitOperations.RotateLeft(b, 30);
            b = a;
            a = temp;
        }

        for (int t = 40; t < 60; t++)
        {
            uint temp = unchecked(BitOperations.RotateLeft(a, 5) + ((b & c) | (d & (b | c))) + e + 0x8F1BBCDCu + w[t]);
            e = d;
            d = c;
            c = BitOperations.RotateLeft(b, 30);
            b = a;
            a = temp;
        }

        for (int t = 60; t < 80; t++)
        {
            uint temp = unchecked(BitOperations.RotateLeft(a, 5) + (b ^ c ^ d) + e + 0xCA62C1D6u + w[t]);
            e = d;
            d = c;
            c = BitOperations.RotateLeft(b, 30);
            b = a;
            a = temp;
        }

        state[0] = unchecked(state[0] + a);
        state[1] = unchecked(state[1] + b);
        state[2] = unchecked(state[2] + c);
        state[3] = unchecked(state[3] + d);
        state[4] = unchecked(state[4] + e);
    }
}
