using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace ILCompiler.DirectLink
{
    /// <summary>
    /// 128-битный хеш содержимого: четыре дорожки умножения со свёрткой, несколько гигабайт в секунду на ядро.
    /// Не криптографический: ключ кеша и build-id защищаются от случайного совпадения, не от подделки.
    /// </summary>
    internal struct FastHash
    {
        private const ulong K0 = 0xa0761d6478bd642f, K1 = 0xe7037ed1a0b428db, K2 = 0x8ebc6af09c88c6e3, K3 = 0x589965cc75374cc3;

        private ulong _a, _b;

        public static FastHash Create() => new FastHash { _a = K0, _b = K1 };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong Mix(ulong x, ulong y)
        {
            ulong high = Math.BigMul(x, y, out ulong low);
            return high ^ low;
        }

        public void Add(ulong value)
        {
            _a = Mix(_a ^ value, K2);
            _b = Mix(_b ^ BitOperationsRotate(value), K3) + _a;
        }

        private static ulong BitOperationsRotate(ulong value) => (value << 29) | (value >> 35);

        public void Add(string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            Add(bytes);
        }

        public void Add(FastHash other)
        {
            Add(other._a);
            Add(other._b);
        }

        public void Add(ReadOnlySpan<byte> data)
        {
            ulong s0 = _a ^ K0, s1 = _b ^ K1, s2 = _a ^ K2, s3 = _b ^ K3;
            int length = data.Length;
            while (data.Length >= 64)
            {
                ReadOnlySpan<ulong> words = MemoryMarshal.Cast<byte, ulong>(data.Slice(0, 64));
                s0 = Mix(words[0] ^ K0, words[1] ^ s0);
                s1 = Mix(words[2] ^ K1, words[3] ^ s1);
                s2 = Mix(words[4] ^ K2, words[5] ^ s2);
                s3 = Mix(words[6] ^ K3, words[7] ^ s3);
                data = data.Slice(64);
            }

            if (data.Length > 0)
            {
                Span<byte> tail = stackalloc byte[64];
                tail.Clear();
                data.CopyTo(tail);
                ReadOnlySpan<ulong> words = MemoryMarshal.Cast<byte, ulong>(tail);
                s0 = Mix(words[0] ^ K0, words[1] ^ s0);
                s1 = Mix(words[2] ^ K1, words[3] ^ s1);
                s2 = Mix(words[4] ^ K2, words[5] ^ s2);
                s3 = Mix(words[6] ^ K3, words[7] ^ s3);
            }

            Add(s0);
            Add(s1);
            Add(s2);
            Add(s3);
            Add((ulong)length);
        }

        public readonly void Write(Span<byte> destination)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(destination, _a);
            BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(8), _b);
        }

        public override readonly string ToString() => $"{_a:x16}{_b:x16}";
    }
}
