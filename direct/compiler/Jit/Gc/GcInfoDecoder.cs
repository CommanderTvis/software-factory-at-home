// Чтение сведений для сборщика мусора: для проверок и для показа содержимого.
// Скорость не важна; читает всё, что умеет записать RyuJIT под x64, кроме переменного числа аргументов
// и Edit and Continue, которых в NativeAOT нет.

using System;
using System.Collections.Generic;
using System.Text;

namespace Sfah.Direct
{
    /// <summary>Содержимое GC info в явном виде.</summary>
    internal sealed class GcInfoFacts
    {
        public struct Slot
        {
            /// <summary>Номер регистра; -1, если место в стеке.</summary>
            public int Register;
            public GcStackBase Base;
            public int Offset;
            public GcSlotFlags Flags;

            public override readonly string ToString()
            {
                string text = Register >= 0 ? ((Reg)Register).ToString().ToLowerInvariant()
                    : $"[{Base switch { GcStackBase.CallerSp => "caller", GcStackBase.Sp => "rsp", _ => "frame" }}{Offset:+#;-#;+0}]";
                if ((Flags & GcSlotFlags.Interior) != 0) text += "*";
                if ((Flags & GcSlotFlags.Pinned) != 0) text += "!";
                if ((Flags & GcSlotFlags.Untracked) != 0) text += "~";
                return text;
            }
        }

        public int CodeLength;
        public int FrameRegister = -1;
        public int OutgoingArea;
        public int ContextSlot = GcInfoEncoder.NoSlot;
        public GcContextKind ContextKind;
        public int ReversePInvokeSlot = GcInfoEncoder.NoSlot;
        public int GsCookieSlot = GcInfoEncoder.NoSlot;
        public int PrologEnd;
        public int EpilogStart;
        public bool ReportOnlyLeaf;
        public bool Slim;

        public readonly List<Slot> Slots = [];
        public int TrackedSlots;
        public readonly List<(int Offset, int[] Live)> SafePoints = [];
        public readonly List<(int Start, int Length)> Ranges = [];
        /// <summary>Изменения внутри участков, адреса от начала метода; живое на начало участка — изменение на нём.</summary>
        public readonly List<(int Offset, int Slot, bool Live)> Changes = [];

        /// <summary>Чем пользовалась запись: для отчёта о полноте проверки.</summary>
        public bool Indirect, Runs, SwappedRuns;
        /// <summary>Размер записи в байтах.</summary>
        public int Size;

        /// <summary>Те же сведения заново; порядок мест сохраняется.</summary>
        public ReadOnlySpan<byte> Encode(GcInfoEncoder to)
        {
            to.Reset(CodeLength);
            to.FrameRegister = FrameRegister;
            to.OutgoingArea = OutgoingArea;
            to.ContextSlot = ContextSlot;
            to.ContextKind = ContextKind;
            to.ReversePInvokeSlot = ReversePInvokeSlot;
            to.GsCookieSlot = GsCookieSlot;
            to.PrologEnd = PrologEnd;
            to.EpilogStart = EpilogStart;
            to.ReportOnlyLeaf = ReportOnlyLeaf;
            var ids = new int[Slots.Count];
            for (int i = 0; i < ids.Length; i++)
                ids[i] = Slots[i].Register >= 0
                    ? to.Register((Reg)Slots[i].Register, Slots[i].Flags)
                    : to.Stack(Slots[i].Base, Slots[i].Offset, Slots[i].Flags);
            foreach (var (offset, live) in SafePoints)
            {
                var set = new ulong[(to.SlotCount + 63) / 64];
                foreach (int slot in live)
                    set[ids[slot] / 64] |= 1ul << ids[slot];
                to.SafePoint(offset, set);
            }
            foreach (var (start, length) in Ranges)
                to.Range(start, length);
            foreach (var (offset, slot, live) in Changes)
                to.SetLive(offset, ids[slot], live);
            return to.Finish();
        }

        /// <summary>Однозначный текст; равенство текстов — равенство сведений.</summary>
        public override string ToString()
        {
            var text = new StringBuilder();
            text.Append($"code {CodeLength}, frame {(FrameRegister < 0 ? "-" : ((Reg)FrameRegister).ToString())}, out {OutgoingArea}");
            if (ContextSlot != GcInfoEncoder.NoSlot) text.Append($", context {ContextKind} {ContextSlot}, prolog {PrologEnd}");
            if (GsCookieSlot != GcInfoEncoder.NoSlot) text.Append($", cookie {GsCookieSlot}, valid {PrologEnd}..{EpilogStart}");
            if (ReversePInvokeSlot != GcInfoEncoder.NoSlot) text.Append($", reverse {ReversePInvokeSlot}");
            if (ReportOnlyLeaf) text.Append(", leaf only");
            text.Append('\n');
            for (int i = TrackedSlots; i < Slots.Count; i++)
                text.Append($"{Slots[i]} ");
            text.Append('\n');
            foreach (var (offset, live) in SafePoints)
            {
                text.Append($"{offset:x}:");
                foreach (int slot in live)
                    text.Append($" {Slots[slot]}");
                text.Append('\n');
            }
            foreach (var (start, length) in Ranges)
                text.Append($"{start:x}..{start + length:x}\n");
            foreach (var (offset, slot, live) in Changes)
                text.Append($"{offset:x} {(live ? '+' : '-')}{Slots[slot]}\n");
            return text.ToString();
        }
    }

    internal ref struct GcInfoDecoder
    {
        private readonly ReadOnlySpan<byte> _bytes;
        private int _at;
        private readonly GcInfoFacts _facts;
        /// <summary>Самый дальний прочитанный бит.</summary>
        private int _end;

        private GcInfoDecoder(ReadOnlySpan<byte> bytes)
        {
            _bytes = bytes;
            _at = 0;
            _end = 0;
            _facts = new GcInfoFacts();
        }

        /// <summary>bytes могут быть длиннее записи; её размер будет в Size.</summary>
        public static GcInfoFacts Decode(ReadOnlySpan<byte> bytes)
        {
            var decoder = new GcInfoDecoder(bytes);
            decoder.Run();
            decoder._facts.Size = (decoder._end + 7) / 8;
            return decoder._facts;
        }

        private void Run()
        {
            GcInfoFacts f = _facts;
            f.Slim = !Bit();
            if (f.Slim)
            {
                if (Bit())
                    f.FrameRegister = 5;
                f.CodeLength = (int)Unsigned(8);
            }
            else
            {
                if (Bit())
                    throw new NotSupportedException("переменное число аргументов");
                Bit();
                bool cookie = Bit();
                Bit();
                f.ContextKind = (GcContextKind)Bits(2);
                bool frame = Bit();
                f.ReportOnlyLeaf = Bit();
                if (Bit())
                    throw new NotSupportedException("Edit and Continue");
                bool reverse = Bit();
                f.CodeLength = (int)Unsigned(8);
                bool context = f.ContextKind != GcContextKind.None;
                if (cookie || context)
                    f.PrologEnd = (int)Unsigned(5) + 1;
                if (cookie)
                {
                    f.EpilogStart = f.CodeLength - (int)Unsigned(3);
                    f.GsCookieSlot = Signed(6) << 3;
                }
                if (context)
                    f.ContextSlot = Signed(6) << 3;
                if (frame)
                    f.FrameRegister = (int)Unsigned(3) ^ 5;
                if (reverse)
                    f.ReversePInvokeSlot = Signed(6) << 3;
                f.OutgoingArea = (int)Unsigned(3) << 3;
            }

            int sites = (int)Unsigned(2);
            int ranges = f.Slim ? 0 : (int)Unsigned(1);
            var offsets = new int[sites];
            for (int i = 0; i < sites; i++)
                offsets[i] = (int)Bits(CeilLog2(f.CodeLength));
            int last = 0, total = 0;
            for (int i = 0; i < ranges; i++)
            {
                int start = last + (int)Unsigned(6);
                int length = (int)Unsigned(6) + 1;
                f.Ranges.Add((start, length));
                last = start + length;
                total += length;
            }

            int registers = Bit() ? (int)Unsigned(2) : 0;
            int stack = 0, free = 0;
            if (Bit())
            {
                stack = (int)Unsigned(2);
                free = (int)Unsigned(1);
            }
            f.TrackedSlots = registers + stack;
            var slot = new GcInfoFacts.Slot();
            for (int i = 0; i < registers; i++)
            {
                if (i == 0 || slot.Flags != 0)
                {
                    slot.Register = (int)Unsigned(3);
                    slot.Flags = (GcSlotFlags)Bits(2);
                }
                else
                    slot.Register += (int)Unsigned(2) + 1;
                f.Slots.Add(slot);
            }
            Stack(stack, GcSlotFlags.None);
            Stack(free, GcSlotFlags.Untracked);

            if (sites > 0)
                Sites(offsets, f.TrackedSlots);
            if (ranges > 0 && f.TrackedSlots > 0)
                Chunks(total, f.TrackedSlots);
        }

        private void Stack(int count, GcSlotFlags kind)
        {
            var slot = new GcInfoFacts.Slot { Register = -1 };
            for (int i = 0; i < count; i++)
            {
                slot.Base = (GcStackBase)Bits(2);
                if (i == 0 || (slot.Flags & ~GcSlotFlags.Untracked) != 0)
                {
                    slot.Offset = Signed(6) << 3;
                    slot.Flags = (GcSlotFlags)Bits(2) | kind;
                }
                else
                    slot.Offset += (int)Unsigned(4) << 3;
                _facts.Slots.Add(slot);
            }
        }

        private void Sites(int[] offsets, int tracked)
        {
            if (tracked == 0)
            {
                foreach (int offset in offsets)
                    _facts.SafePoints.Add((offset, []));
                return;
            }

            int bits = 0;
            if (Bit())
            {
                _facts.Indirect = true;
                bits = (int)Unsigned(3) + 1;
            }
            int table = _at;
            int sets = (table + offsets.Length * bits + 7) & ~7;
            for (int i = 0; i < offsets.Length; i++)
            {
                if (bits != 0)
                {
                    _at = table + i * bits;
                    _at = sets + (int)Bits(bits);
                    _facts.SafePoints.Add((offsets[i], Vector(tracked)));
                }
                else
                    _facts.SafePoints.Add((offsets[i], Plain(tracked)));
            }
        }

        private void Chunks(int total, int tracked)
        {
            int bits = (int)Unsigned(3);
            if (bits == 0)
                return;
            int chunks = (total + 63) / 64;
            var pointers = new int[chunks];
            for (int i = 0; i < chunks; i++)
                pointers[i] = (int)Bits(bits);
            int start = (_at + 7) & ~7;

            // Состояние каждого места по каждому адресу склеенных участков, затем обратно в изменения
            var live = new bool[tracked];
            var found = new List<(int Offset, int Slot, bool Live)>();
            for (int chunk = 0; chunk < chunks; chunk++)
            {
                if (pointers[chunk] == 0)
                    continue;
                _at = start + pointers[chunk] - 1;
                int[] could = Vector(tracked);
                var final = new bool[could.Length];
                for (int i = 0; i < could.Length; i++)
                    final[i] = Bit();
                var mentioned = new bool[tracked];
                for (int i = 0; i < could.Length; i++)
                {
                    int slot = could[i];
                    mentioned[slot] = true;
                    var changes = new List<int>();
                    while (Bit())
                        changes.Add((int)Bits(6));
                    bool now = final[i] ^ (changes.Count & 1) != 0;
                    if (now != live[slot])
                        found.Add((chunk * 64, slot, now));
                    int before = 0;
                    foreach (int delta in changes)
                    {
                        if (delta <= before)
                            throw new InvalidOperationException("изменения идут не по возрастанию");
                        before = delta;
                        now = !now;
                        found.Add((chunk * 64 + delta, slot, now));
                    }
                    live[slot] = final[i];
                }
                for (int slot = 0; slot < tracked; slot++)
                {
                    if (live[slot] && !mentioned[slot])
                        throw new InvalidOperationException("живое место пропущено в части метода");
                }
            }

            found.Sort((a, b) => a.Offset != b.Offset ? a.Offset.CompareTo(b.Offset) : a.Slot.CompareTo(b.Slot));
            int range = 0, passed = 0;
            foreach (var (offset, slot, now) in found)
            {
                while (offset >= passed + _facts.Ranges[range].Length)
                    passed += _facts.Ranges[range++].Length;
                _facts.Changes.Add((offset - passed + _facts.Ranges[range].Start, slot, now));
            }
        }

        private int[] Plain(int count)
        {
            var set = new List<int>();
            for (int i = 0; i < count; i++)
            {
                if (Bit())
                    set.Add(i);
            }
            return set.ToArray();
        }

        private int[] Vector(int count)
        {
            if (!Bit())
                return Plain(count);
            _facts.Runs = true;
            bool swap = Bit();
            _facts.SwappedRuns |= swap;
            var set = new List<int>();
            int at = (int)Unsigned(swap ? 2 : 4);
            for (bool live = true; at < count; live = !live)
            {
                int length = (int)Unsigned(live != swap ? 2 : 4) + 1;
                for (int i = 0; i < length; i++, at++)
                {
                    if (live)
                        set.Add(at);
                }
            }
            if (at != count)
                throw new InvalidOperationException("серии длиннее таблицы мест");
            return set.ToArray();
        }

        private bool Bit() => Bits(1) != 0;

        private uint Bits(int count)
        {
            uint value = 0;
            for (int i = 0; i < count; i++, _at++)
                value |= (uint)(_bytes[_at >> 3] >> (_at & 7) & 1) << i;
            _end = Math.Max(_end, _at);
            return value;
        }

        private uint Unsigned(int bits)
        {
            uint value = 0;
            for (int shift = 0; ; shift += bits)
            {
                uint part = Bits(bits + 1);
                value |= (part & ((1u << bits) - 1)) << shift;
                if (part >> bits == 0)
                    return value;
            }
        }

        private int Signed(int bits)
        {
            uint value = 0;
            for (int shift = 0; ; shift += bits)
            {
                uint part = Bits(bits + 1);
                value |= (part & ((1u << bits) - 1)) << shift;
                if (part >> bits == 0)
                {
                    int unused = 32 - shift - bits;
                    return unused > 0 ? (int)(value << unused) >> unused : (int)value;
                }
            }
        }

        private static int CeilLog2(int value)
        {
            int bits = 0;
            while (1L << bits < value)
                bits++;
            return bits;
        }
    }
}
