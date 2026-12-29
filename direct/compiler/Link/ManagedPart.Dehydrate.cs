using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

using ILCompiler.DependencyAnalysis;

using Internal.Runtime;

using ObjectData = ILCompiler.DependencyAnalysis.ObjectNode.ObjectData;

namespace ILCompiler.DirectLink
{
    internal sealed partial class ManagedPart
    {
        /// <summary>Часть потока команд, по которому среда при запуске восстанавливает таблицы методов и прочие данные со ссылками.</summary>
        private sealed class Stream
        {
            public byte[] Bytes = new byte[64 * 1024];
            public int Length;
            /// <summary>32-битные относительные ссылки внутри потока.</summary>
            public readonly List<(int Offset, ulong Key, int Delta)> References = new();
            private readonly byte[] _command = new byte[4];

            public Span<byte> Take(int count)
            {
                if (Length + count > Bytes.Length)
                    Array.Resize(ref Bytes, Math.Max(Bytes.Length * 2, Length + count));
                Length += count;
                return Bytes.AsSpan(Length - count, count);
            }

            public void Command(int command, int payload)
            {
                int size = DehydratedDataCommand.Encode(command, payload, _command);
                _command.AsSpan(0, size).CopyTo(Take(size));
            }
        }

        private Stream[] _streams;
        private int[] _streamOffsets;
        private ulong[] _table;
        private int _tableOffset;
        private readonly Dictionary<ulong, int> _tableIndex = new();

        /// <summary>Тот же формат, что у DehydratedDataNode, но частями на всех ядрах. Место каждого узла в .hydrated известно заранее, поэтому части не зависят друг от друга.</summary>
        private void Dehydrate()
        {
            var nodes = new List<int>();
            for (int i = _firstUnordered; i < _firstLate; i++)
                if (_entries[i].Section == Kind.Hydrated)
                    nodes.Add(i);
            if (nodes.Count == 0)
            {
                _entries[_dehydrated].Data = new ObjectData([], [], 1, []);
                _streams = [];
                _table = [];
                return;
            }

            const int Batch = 512;
            int batches = (nodes.Count + Batch - 1) / Batch;
            var counts = new Dictionary<ulong, int>();
            int next = 0;
            ProgramWriter.RunWorkers(_parallelism, () =>
            {
                var mine = new Dictionary<ulong, int>();
                int batch;
                while ((batch = Interlocked.Increment(ref next) - 1) < batches)
                    foreach (int node in CollectionsMarshal.AsSpan(nodes).Slice(batch * Batch, Math.Min(Batch, nodes.Count - batch * Batch)))
                        foreach (ref readonly Relocation relocation in _entries[node].Data.Relocs.AsSpan())
                            CollectionsMarshal.GetValueRefOrAddDefault(mine, Find(relocation.Target), out _)++;
                lock (counts)
                    foreach ((ulong key, int count) in mine)
                        CollectionsMarshal.GetValueRefOrAddDefault(counts, key, out _) += count;
            });
            // Частые цели уходят в таблицу: ссылка на них занимает от одного байта вместо пяти.
            _table = counts.Where(pair => pair.Value >= 3).OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key).Select(pair => pair.Key).ToArray();
            for (int i = 0; i < _table.Length; i++)
                _tableIndex.Add(_table[i], i);

            var gaps = new int[nodes.Count];
            ulong position = 0;
            for (int i = 0; i < nodes.Count; i++)
            {
                ObjectData data = _entries[nodes[i]].Data;
                ulong start = Elf.Align(position, (ulong)data.Alignment);
                gaps[i] = (int)(start - position);
                position = start + (ulong)data.Data.Length;
            }

            _streams = new Stream[batches];
            next = 0;
            ProgramWriter.RunWorkers(_parallelism, () =>
            {
                int batch;
                while ((batch = Interlocked.Increment(ref next) - 1) < batches)
                {
                    var stream = new Stream();
                    for (int i = batch * Batch; i < Math.Min(nodes.Count, (batch + 1) * Batch); i++)
                    {
                        if (gaps[i] > 0)
                            stream.Command(DehydratedDataCommand.ZeroFill, gaps[i]);
                        Dehydrate(stream, _entries[nodes[i]]);
                    }
                    _streams[batch] = stream;
                }
            });

            // Начало: ссылка на .hydrated и длина потока.
            _streamOffsets = new int[batches];
            int length = 8;
            for (int i = 0; i < batches; i++)
            {
                _streamOffsets[i] = length;
                length += _streams[i].Length;
            }
            _tableOffset = length;
            _entries[_dehydrated].Data = new ObjectData(new byte[length + _table.Length * 4], [], 4, []);
        }

        private void Dehydrate(Stream stream, in Entry entry)
        {
            ReadOnlySpan<byte> data = entry.Data.Data;
            ReadOnlySpan<Relocation> relocations = entry.Data.Relocs;
            int position = 0;
            for (int i = 0; i < relocations.Length;)
            {
                ref readonly Relocation first = ref relocations[i];
                if (first.Offset < position)
                    throw new LinkRefusal($"{entry.Node}: ссылки не по порядку");
                Literal(stream, data.Slice(position, first.Offset - position));
                position = first.Offset;
                bool pointer = first.RelocType switch
                {
                    RelocType.IMAGE_REL_BASED_DIR64 => true,
                    RelocType.IMAGE_REL_BASED_RELPTR32 => false,
                    _ => throw new LinkRefusal($"{entry.Node}: релокация {first.RelocType} в восстанавливаемых данных не поддержана"),
                };
                (ulong key, int delta) = Read(data, first, pointer);
                if (delta == 0 && _tableIndex.TryGetValue(key, out int index))
                {
                    stream.Command(pointer ? DehydratedDataCommand.PtrReloc : DehydratedDataCommand.RelPtr32Reloc, index);
                    position += pointer ? 8 : 4;
                    i++;
                    continue;
                }

                // Подряд идущие ссылки того же вида на редкие цели: одна команда на всю серию.
                int commandPlace = stream.Length, count = 0;
                stream.Take(1);
                do
                {
                    stream.References.Add((stream.Length, key, delta));
                    stream.Take(4);
                    count++;
                    i++;
                    position += pointer ? 8 : 4;
                    if (count == DehydratedDataCommand.MaxShortPayload || i == relocations.Length || relocations[i].Offset != position || relocations[i].RelocType != first.RelocType)
                        break;
                    (key, delta) = Read(data, relocations[i], pointer);
                }
                while (delta != 0 || !_tableIndex.ContainsKey(key));
                stream.Bytes[commandPlace] = DehydratedDataCommand.EncodeShort(pointer ? DehydratedDataCommand.InlinePtrReloc : DehydratedDataCommand.InlineRelPtr32Reloc, count);
            }
            Literal(stream, data.Slice(position));
        }

        private (ulong Key, int Delta) Read(ReadOnlySpan<byte> data, in Relocation relocation, bool pointer)
        {
            long value = pointer ? MemoryMarshal.Read<long>(data.Slice(relocation.Offset)) : MemoryMarshal.Read<int>(data.Slice(relocation.Offset));
            return (Find(relocation.Target), Checked(value + relocation.Target.Offset));
        }

        private static void Literal(Stream stream, ReadOnlySpan<byte> data)
        {
            const int MinZeros = 4;
            while (data.Length > 0)
            {
                // Кусок до первой серии нулей, которую выгодно записать отдельной командой.
                int literal = 0, zeros = 0;
                for (int i = 0; i < data.Length; i++)
                {
                    if (data[i] == 0)
                    {
                        zeros++;
                    }
                    else if (zeros >= MinZeros)
                    {
                        break;
                    }
                    else
                    {
                        literal += zeros + 1;
                        zeros = 0;
                    }
                }
                if (zeros < MinZeros)
                {
                    literal += zeros;
                    zeros = 0;
                }
                if (literal > 0)
                {
                    stream.Command(DehydratedDataCommand.Copy, literal);
                    data.Slice(0, literal).CopyTo(stream.Take(literal));
                }
                if (zeros > 0)
                    stream.Command(DehydratedDataCommand.ZeroFill, zeros);
                data = data.Slice(literal + zeros);
            }
        }

        private void RenderDehydrated(Span<byte> bytes, ulong address)
        {
            if (_streams.Length == 0)
                return;
            MemoryMarshal.Write(bytes, Checked((long)_bySection[(int)Kind.Hydrated].Address - (long)address));
            MemoryMarshal.Write(bytes.Slice(4), _tableOffset);
            for (int i = 0; i < _streams.Length; i++)
            {
                Stream stream = _streams[i];
                Span<byte> place = bytes.Slice(_streamOffsets[i], stream.Length);
                stream.Bytes.AsSpan(0, stream.Length).CopyTo(place);
                ulong start = address + (ulong)_streamOffsets[i];
                foreach ((int offset, ulong key, int delta) in stream.References)
                    MemoryMarshal.Write(place.Slice(offset), Checked((long)Address(key) + delta - (long)(start + (ulong)offset)));
            }
            for (int i = 0; i < _table.Length; i++)
                MemoryMarshal.Write(bytes.Slice(_tableOffset + i * 4), Checked((long)Address(_table[i]) - (long)(address + (ulong)(_tableOffset + i * 4))));
        }
    }
}
