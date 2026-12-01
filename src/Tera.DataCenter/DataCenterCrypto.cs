// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Tera.DataCenter;

/// <summary>
/// Decrypts (AES-128-CFB) and decompresses (zlib) TERA x64 DataCenter_Final_*.dat files.
/// </summary>
public static class DataCenterCrypto
{
    /// <summary>
    /// Verified GF 115.02 x64 (DataCenter v387463) AES-128-CFB key and IV
    /// (recovered from TERA.exe RVA 0x11F4AF4).
    /// </summary>
    public static readonly byte[] Gf115Key = Convert.FromHexString("3347A174F9040D4768A0B05558DC866B");
    public static readonly byte[] Gf115Iv = Convert.FromHexString("E490562821AF3E1176C98D3CB9EC4601");

    /// <summary>
    /// Decrypts a raw AES-128-CFB buffer (handles non-16-byte-aligned trailing bytes cleanly).
    /// </summary>
    public static byte[] DecryptCfb128(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv)
    {
        if (key.Length != 16) throw new ArgumentException("AES-128 key must be 16 bytes.", nameof(key));
        if (iv.Length != 16) throw new ArgumentException("AES-128 IV must be 16 bytes.", nameof(iv));

        using var aes = Aes.Create();
        aes.Key = key.ToArray();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;

        using var encryptor = aes.CreateEncryptor();
        byte[] output = new byte[ciphertext.Length];
        byte[] feedback = iv.ToArray();
        byte[] keystream = new byte[16];

        int offset = 0;
        while (offset < ciphertext.Length)
        {
            encryptor.TransformBlock(feedback, 0, 16, keystream, 0);
            int chunk = Math.Min(16, ciphertext.Length - offset);
            for (int i = 0; i < chunk; i++)
            {
                byte c = ciphertext[offset + i];
                output[offset + i] = (byte)(c ^ keystream[i]);
                feedback[i] = c;
            }
            offset += chunk;
        }

        return output;
    }

    /// <summary>
    /// Encrypts a buffer using AES-128-CFB (useful for unit tests and roundtrip verification).
    /// </summary>
    public static byte[] EncryptCfb128(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv)
    {
        if (key.Length != 16) throw new ArgumentException("AES-128 key must be 16 bytes.", nameof(key));
        if (iv.Length != 16) throw new ArgumentException("AES-128 IV must be 16 bytes.", nameof(iv));

        using var aes = Aes.Create();
        aes.Key = key.ToArray();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;

        using var encryptor = aes.CreateEncryptor();
        byte[] output = new byte[plaintext.Length];
        byte[] feedback = iv.ToArray();
        byte[] keystream = new byte[16];

        int offset = 0;
        while (offset < plaintext.Length)
        {
            encryptor.TransformBlock(feedback, 0, 16, keystream, 0);
            int chunk = Math.Min(16, plaintext.Length - offset);
            for (int i = 0; i < chunk; i++)
            {
                byte c = (byte)(plaintext[offset + i] ^ keystream[i]);
                output[offset + i] = c;
                feedback[i] = c;
            }
            offset += chunk;
        }

        return output;
    }

    /// <summary>
    /// Decrypts and inflates a DataCenter_Final_*.dat file into its raw unpacked v6 binary image.
    /// </summary>
    public static byte[] UnpackFile(string path, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv)
    {
        byte[] encrypted = File.ReadAllBytes(path);
        return UnpackBytes(encrypted, key, iv);
    }

    public static byte[] UnpackBytes(ReadOnlySpan<byte> encrypted, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv)
    {
        byte[] decrypted = DecryptCfb128(encrypted, key, iv);
        if (decrypted.Length < 6)
            throw new InvalidDataException("Decrypted DataCenter payload is too short.");

        ushort zlibMagic = BinaryPrimitives.ReadUInt16LittleEndian(decrypted.AsSpan(4, 2));
        if ((zlibMagic & 0x000F) != 0x0008) // zlib deflate CM=8
            throw new InvalidDataException($"Invalid zlib header 0x{zlibMagic:X4} at offset 4 — wrong AES key/IV for this DataCenter build.");

        using var input = new MemoryStream(decrypted, 4, decrypted.Length - 4, writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        zlib.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>
    /// Compresses (zlib + 4-byte LE uncompressed length) and encrypts (AES-128-CFB)
    /// an unpacked v6 DataCenter image back into a DataCenter_Final_*.dat payload.
    /// </summary>
    public static byte[] PackBytes(ReadOnlySpan<byte> unpacked, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv)
    {
        using var ms = new MemoryStream();
        byte[] sizePrefix = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(sizePrefix, (uint)unpacked.Length);
        ms.Write(sizePrefix);
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(unpacked);
        return EncryptCfb128(ms.ToArray(), key, iv);
    }
}
