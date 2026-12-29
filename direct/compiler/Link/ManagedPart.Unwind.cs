using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using ILCompiler.DependencyAnalysis;
using ILCompiler.ObjectWriter;

using Internal.TypeSystem;

namespace ILCompiler.DirectLink
{
    internal sealed partial class ManagedPart
    {
        /// <summary>Метод с размоткой: записи .eh_frame по одной на каждый кусок кода и описание для среды (LSDA) со сведениями сборщика мусора.</summary>
        private sealed class Unwind
        {
            public int Node;
            public FrameInfo[] Frames;
            public byte[][] Instructions;
            public byte[] GCInfo;
            public MethodExceptionHandlingInfoNode Handlers;
            public ISymbolNode Associated;
            public FastHash Hash;
            /// <summary>Место описания в .dotnet_eh_table; одинаковые описания общие.</summary>
            public int Lsda;
            /// <summary>Место первой записи в .eh_frame.</summary>
            public int Frame;

            public int MainSize => 1 + (Associated != null ? 4 : 0) + (Handlers != null ? 4 : 0) + GCInfo.Length;
            public int LsdaSize => MainSize + (Frames.Length - 1) * FuncletSize;
            public int LsdaOf(int frame) => Lsda + (frame == 0 ? 0 : MainSize + (frame - 1) * FuncletSize);

            public bool SameLsda(Unwind other)
            {
                if (Handlers != null || Associated != null || other.Handlers != null || other.Associated != null || Frames.Length != other.Frames.Length || !GCInfo.AsSpan().SequenceEqual(other.GCInfo))
                    return false;
                for (int i = 0; i < Frames.Length; i++)
                    if (Frames[i].Flags != other.Frames[i].Flags || Frames[i].StartOffset != other.Frames[i].StartOffset)
                        return false;
                return true;
            }
        }

        private const int FuncletSize = 9;

        // CIE тот же, что у штатного ILC: LSDA и адреса относительные, CFA = rsp + 8, адрес возврата на вершине.
        private static readonly byte[] s_cie =
        [
            20, 0, 0, 0, 0, 0, 0, 0, 1, (byte)'z', (byte)'L', (byte)'R', 0, 1, 0x78, 16, 2, 0x1b, 0x1b, 0x0c, 7, 8, 0x90, 1,
        ];

        private Unwind[] _unwind;
        private readonly List<(int Offset, Unwind Unwind)> _lsdas = new();
        private int _lsdaSize, _unwindSize, _unwindCount;

        int IManagedPart.UnwindSize => _unwindSize;
        int IManagedPart.UnwindCount => _unwindCount;

        private static int RecordSize(byte[] instructions) => Elf.Align(21 + instructions.Length, 4);

        private void BuildUnwind()
        {
            var perNode = new Unwind[_count];
            var cie = new DwarfCie(TargetArchitecture.X64);
            ForAll(0, _count, i =>
            {
                if (_entries[i].Node is not INodeWithCodeInfo { FrameInfos: { } frames } code || frames.Length == 0)
                    return;
                var unwind = new Unwind { Node = i, Frames = frames, Instructions = new byte[frames.Length][], GCInfo = code.GCInfo ?? [], Handlers = code.EHInfo, Associated = code.GetAssociatedDataNode(_factory) };
                for (int frame = 0; frame < frames.Length; frame++)
                    unwind.Instructions[frame] = new DwarfFde(cie, frames[frame].BlobData, default, 0, 0, default, default).Instructions;
                FastHash hash = FastHash.Create();
                hash.Add(unwind.GCInfo);
                foreach (FrameInfo frame in frames)
                    hash.Add((ulong)(uint)frame.StartOffset << 8 | (uint)frame.Flags);
                unwind.Hash = hash;
                perNode[i] = unwind;
            });

            var known = new Dictionary<string, Unwind>(StringComparer.Ordinal);
            var all = new List<Unwind>();
            _unwindSize = s_cie.Length;
            foreach (Unwind unwind in perNode)
            {
                if (unwind == null)
                    continue;
                all.Add(unwind);
                bool shared = false;
                if (unwind.Handlers == null && unwind.Associated == null)
                {
                    if (known.TryGetValue(unwind.Hash.ToString(), out Unwind same))
                        shared = same.SameLsda(unwind);
                    else
                        known.Add(unwind.Hash.ToString(), unwind);
                    if (shared)
                        unwind.Lsda = same.Lsda;
                }
                if (!shared)
                {
                    unwind.Lsda = _lsdaSize;
                    _lsdas.Add((_lsdaSize, unwind));
                    _lsdaSize += unwind.LsdaSize;
                }
                unwind.Frame = _unwindSize;
                foreach (byte[] instructions in unwind.Instructions)
                    _unwindSize += RecordSize(instructions);
                _unwindCount += unwind.Frames.Length;
            }
            _unwind = all.ToArray();
        }

        private void RenderLsda(Span<byte> bytes, ulong address, int first, int last)
        {
            int start = _lsdas[first].Offset;
            for (int i = first; i < last; i++)
            {
                (int offset, Unwind unwind) = _lsdas[i];
                int position = offset - start;
                FrameInfoFlags flags = unwind.Frames[0].Flags | (unwind.Handlers != null ? FrameInfoFlags.HasEHInfo : 0) | (unwind.Associated != null ? FrameInfoFlags.HasAssociatedData : 0);
                bytes[position++] = (byte)flags;
                if (unwind.Associated != null)
                    Reference(bytes, unwind.Associated);
                if (unwind.Handlers != null)
                    Reference(bytes, unwind.Handlers);
                unwind.GCInfo.CopyTo(bytes.Slice(position));
                position += unwind.GCInfo.Length;
                for (int frame = 1; frame < unwind.Frames.Length; frame++)
                {
                    bytes[position++] = (byte)unwind.Frames[frame].Flags;
                    MemoryMarshal.Write(bytes.Slice(position), offset - start - position);
                    MemoryMarshal.Write(bytes.Slice(position + 4), unwind.Frames[frame].StartOffset - unwind.Frames[0].StartOffset);
                    position += 8;
                }

                void Reference(Span<byte> bytes, ISymbolNode target)
                {
                    MemoryMarshal.Write(bytes.Slice(position), Checked((long)Address(Find(target)) + target.Offset - (long)(address + (ulong)position)));
                    position += 4;
                }
            }
        }

        void IManagedPart.RenderUnwind(Span<byte> destination, ulong address, Span<(ulong Start, ulong Record)> table)
        {
            s_cie.CopyTo(destination);
            int row = 0;
            foreach (Unwind unwind in _unwind)
            {
                int position = unwind.Frame;
                ulong code = _addresses[unwind.Node];
                for (int i = 0; i < unwind.Frames.Length; i++)
                {
                    byte[] instructions = unwind.Instructions[i];
                    Span<byte> record = destination.Slice(position, RecordSize(instructions));
                    ulong here = address + (ulong)position, start = code + (ulong)unwind.Frames[i].StartOffset;
                    MemoryMarshal.Write(record, record.Length - 4);
                    MemoryMarshal.Write(record.Slice(4), position + 4);
                    MemoryMarshal.Write(record.Slice(8), Checked((long)start - (long)(here + 8)));
                    MemoryMarshal.Write(record.Slice(12), unwind.Frames[i].EndOffset - unwind.Frames[i].StartOffset);
                    record[16] = 4;
                    MemoryMarshal.Write(record.Slice(17), Checked((long)(_ehTable.Address + (ulong)unwind.LsdaOf(i)) - (long)(here + 17)));
                    instructions.CopyTo(record.Slice(21));
                    record.Slice(21 + instructions.Length).Clear();
                    table[row++] = (start, here);
                    position += record.Length;
                }
            }
        }
    }
}
