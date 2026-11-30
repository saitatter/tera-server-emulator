// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Crypto;

/// <summary>
/// Byte-level key manipulation helpers used during TERA's 128-byte handshake key derivation.
/// </summary>
public static class KeyUtils
{
    public const int KeySize = 128;

    /// <summary>
    /// Cyclically rotates <paramref name="source"/> by <paramref name="shift"/> bytes into <paramref name="destination"/>.
    /// </summary>
    public static void ShiftKey(ReadOnlySpan<byte> source, Span<byte> destination, int shift, bool shiftRight)
    {
        if (source.Length != KeySize || destination.Length != KeySize)
        {
            throw new ArgumentException($"Keys must be exactly {KeySize} bytes.");
        }

        int n = ((shift % KeySize) + KeySize) % KeySize;
        for (int i = 0; i < KeySize; i++)
        {
            int target = shiftRight
                ? (i + n) % KeySize
                : (i + KeySize - n) % KeySize;
            destination[target] = source[i];
        }
    }

    /// <summary>
    /// Computes the byte-wise XOR of two 128-byte keys.
    /// </summary>
    public static void XorKey(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> destination)
    {
        if (a.Length != KeySize || b.Length != KeySize || destination.Length != KeySize)
        {
            throw new ArgumentException($"Keys must be exactly {KeySize} bytes.");
        }

        for (int i = 0; i < KeySize; i++)
        {
            destination[i] = (byte)(a[i] ^ b[i]);
        }
    }
}
