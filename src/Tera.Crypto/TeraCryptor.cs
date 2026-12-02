// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Tera.Crypto;

/// <summary>
/// Clean-room implementation of TERA's Pike stream cipher (Ross Anderson's lagged Fibonacci generator).
/// Uses three additive lagged registers (sizes 55, 57, 58) seeded via iterative SHA-0 expansion.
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
        buffer[0] = 128;
        for (int i = 1; i < ExpandedKeySize; i++)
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint NextWord()
    {
        bool a = _r0.Carry, b = _r1.Carry, c = _r2.Carry;
        bool majority = (a & b) | (c & (a | b));

        _r0.Step(a == majority);
        _r1.Step(b == majority);
        _r2.Step(c == majority);

        return _r0.Sum ^ _r1.Sum ^ _r2.Sum;
    }

    private sealed class CryptorRegister
    {
        private readonly uint[] _sums;
        private readonly bool[] _carries;
        private readonly int _lag;
        private int _position;

        public bool Carry { get; private set; }
        public uint Sum { get; private set; }

        public CryptorRegister(int size, int initialPos2)
        {
            _sums = new uint[size];
            _carries = new bool[size];
            _lag = initialPos2;
        }

        public int Load(ReadOnlySpan<byte> source, int offset)
        {
            int size = _sums.Length;
            for (int i = 0; i < size; i++)
            {
                uint a = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(offset + i * 4, 4));
                uint b = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(offset + ((i + _lag) % size) * 4, 4));
                ulong wide = (ulong)a + b;
                _sums[i] = unchecked((uint)wide);
                _carries[i] = wide > uint.MaxValue;
            }
            return offset + size * 4;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Step(bool advance)
        {
            int position = _position;
            Sum = advance ? _sums[position] : Sum;
            Carry = advance ? _carries[position] : Carry;
            int next = position + (advance ? 1 : 0);
            _position = next == _sums.Length ? 0 : next;
        }
    }
}
