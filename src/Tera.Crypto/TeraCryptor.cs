// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;

namespace Tera.Crypto;

/// <summary>
/// Clean-room implementation of TERA's Bluehole stream cipher.
/// Uses three additive lagged shift registers (sizes 55, 57, 58) seeded via iterative SHA-0 expansion.
/// </summary>
public sealed class TeraCryptor
{
    private const int ExpandedKeySize = (55 + 57 + 58) * sizeof(uint); // 680 bytes = 34 * 20

    private readonly CryptorRegister _r0 = new(55, 31);
    private readonly CryptorRegister _r1 = new(57, 50);
    private readonly CryptorRegister _r2 = new(58, 39);

    private uint _changeData;
    private int _changeLen;

    public TeraCryptor(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeyUtils.KeySize)
        {
            throw new ArgumentException($"Key must be exactly {KeyUtils.KeySize} bytes.", nameof(key));
        }

        Span<byte> buffer = stackalloc byte[ExpandedKeySize];
        for (int i = 0; i < ExpandedKeySize; i++)
        {
            buffer[i] = key[i % KeyUtils.KeySize];
        }

        Span<byte> digest = stackalloc byte[Sha0.HashSizeBytes];
        for (int offset = 0; offset < ExpandedKeySize; offset += Sha0.HashSizeBytes)
        {
            Sha0.ComputeLittleEndian(buffer, digest);
            digest.CopyTo(buffer.Slice(offset, Sha0.HashSizeBytes));
        }

        int pos = 0;
        pos = _r0.Load(buffer, pos);
        pos = _r1.Load(buffer, pos);
        _r2.Load(buffer, pos);
    }

    /// <summary>
    /// Encrypts or decrypts <paramref name="data"/> in-place (symmetric XOR stream cipher).
    /// </summary>
    public void Apply(Span<byte> data)
    {
        int i = 0;
        int len = data.Length;

        // Consume any leftover keystream bytes from a previous non-4-byte-aligned call
        if (_changeLen > 0)
        {
            int consume = Math.Min(_changeLen, len);
            int shiftOffset = 4 - _changeLen;
            for (int k = 0; k < consume; k++)
            {
                data[i++] ^= (byte)(_changeData >> ((shiftOffset + k) * 8));
            }
            _changeLen -= consume;
        }

        // Process full 4-byte blocks
        while (len - i >= 4)
        {
            uint keystream = NextWord();
            uint block = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(data.Slice(i, 4), block ^ keystream);
            i += 4;
        }

        // Process remaining 1..3 tail bytes and save leftover keystream bytes
        int remaining = len - i;
        if (remaining > 0)
        {
            _changeData = NextWord();
            for (int k = 0; k < remaining; k++)
            {
                data[i++] ^= (byte)(_changeData >> (k * 8));
            }
            _changeLen = 4 - remaining;
        }
    }

    private uint NextWord()
    {
        int sumCount = _r0.Sum + _r1.Sum + _r2.Sum;
        int majority = sumCount >= 2 ? 1 : 0;

        if (_r0.Sum == majority) _r0.Step();
        if (_r1.Sum == majority) _r1.Step();
        if (_r2.Sum == majority) _r2.Step();

        return _r0.Current ^ _r1.Current ^ _r2.Current;
    }

    private sealed class CryptorRegister
    {
        private readonly uint[] _buffer;
        private readonly int _size;
        private int _pos1;
        private int _pos2;

        public int Sum { get; private set; }
        public uint Current => _buffer[_pos1];

        public CryptorRegister(int size, int initialPos2)
        {
            _size = size;
            _buffer = new uint[size];
            _pos1 = 0;
            _pos2 = initialPos2;
            Sum = 0;
        }

        public int Load(ReadOnlySpan<byte> source, int offset)
        {
            for (int i = 0; i < _size; i++)
            {
                _buffer[i] = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(offset, 4));
                offset += 4;
            }
            return offset;
        }

        public void Step()
        {
            uint v1 = _buffer[_pos1];
            uint v2 = _buffer[_pos2];
            uint min = v1 <= v2 ? v1 : v2;
            uint next = unchecked(v1 + v2);

            _buffer[_pos1] = next;
            Sum = min > next ? 1 : 0;

            _pos1++;
            if (_pos1 == _size) _pos1 = 0;

            _pos2++;
            if (_pos2 == _size) _pos2 = 0;
        }
    }
}
