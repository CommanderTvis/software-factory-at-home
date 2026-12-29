using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace ILCompiler.DirectLink
{
    /// <summary>Адрес узла графа по самому объекту узла. Запись и чтение из многих потоков, без имён символов: их построение стоит дороже всей компоновки.</summary>
    internal sealed class NodeMap
    {
        private readonly object[] _keys;
        private readonly ulong[] _values;
        private readonly int _mask;

        public NodeMap(int count)
        {
            int size = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, count * 2));
            _keys = new object[size];
            _values = new ulong[size];
            _mask = size - 1;
        }

        private static int Hash(object key)
        {
            uint hash = (uint)RuntimeHelpers.GetHashCode(key) * 0x9e3779b1;
            return (int)(hash >> 7 ^ hash);
        }

        /// <summary>false, если узел уже записан.</summary>
        public bool Add(object key, ulong value)
        {
            for (int i = Hash(key) & _mask; ; i = i + 1 & _mask)
            {
                object found = Volatile.Read(ref _keys[i]) ?? Interlocked.CompareExchange(ref _keys[i], key, null);
                if (found == null)
                {
                    _values[i] = value;
                    return true;
                }
                if (found == key)
                    return false;
            }
        }

        public bool TryGet(object key, out ulong value)
        {
            for (int i = Hash(key) & _mask; ; i = i + 1 & _mask)
            {
                object found = _keys[i];
                if (found == key)
                {
                    value = _values[i];
                    return true;
                }
                if (found == null)
                {
                    value = 0;
                    return false;
                }
            }
        }
    }
}
