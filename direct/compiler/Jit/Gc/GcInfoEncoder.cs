// Запись сведений для сборщика мусора в том же виде, что у RyuJIT (GC info версии 4, x64).
// Формат описан в coreclr/gcinfo/gcinfoencoder.cpp и читается coreclr/vm/gcinfodecoder.cpp.

using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Sfah.Direct
{
    [Flags]
    internal enum GcSlotFlags : byte
    {
        None = 0,
        /// <summary>Указатель внутрь объекта (byref).</summary>
        Interior = 1,
        Pinned = 2,
        /// <summary>Место жито на протяжении всего метода; только для мест в стеке.</summary>
        Untracked = 4,
    }

    /// <summary>От чего отсчитано смещение места в стеке.</summary>
    internal enum GcStackBase : byte
    {
        /// <summary>Значение rsp у вызывающего до инструкции call.</summary>
        CallerSp = 0,
        Sp = 1,
        /// <summary>Регистр кадра из GcInfoEncoder.FrameRegister.</summary>
        Frame = 2,
    }

    internal enum GcContextKind : byte
    {
        None = 0,
        MethodTable = 1,
        MethodDesc = 2,
        This = 3,
    }

    /// <summary>
    /// Порядок работы: Reset, поля заголовка, места (Register, Stack), затем либо точки вызовов
    /// (SafePoint по возрастанию адреса), либо прерываемые участки (Range) с SetLive, и Finish.
    /// Память переиспользуется от метода к методу.
    /// </summary>
    internal sealed class GcInfoEncoder
    {
        public const int NoSlot = int.MinValue;

        private const byte IsRegister = 8;
        private const int ChunkSize = 64;
        private const int SkipBase = 4;
        private const int RunBase = 2;

        private struct Slot
        {
            /// <summary>Номер регистра или смещение в стеке.</summary>
            public int Place;
            public byte Base;
            /// <summary>GcSlotFlags и IsRegister.</summary>
            public byte Flags;
        }

        private struct Site
        {
            public int Offset;
            public int Start;
            public int Words;
            public int Set;
        }

        private struct CodeRange
        {
            public int Start;
            public int Stop;
        }

        // Заголовок

        public int CodeLength;
        /// <summary>Регистр кадра или -1.</summary>
        public int FrameRegister;
        /// <summary>Размер области исходящих аргументов внизу кадра.</summary>
        public int OutgoingArea;
        /// <summary>Место параметра с обобщённым контекстом относительно rsp вызывающего; NoSlot, если его нет.</summary>
        public int ContextSlot;
        public GcContextKind ContextKind;
        /// <summary>Место кадра обратного P/Invoke относительно FrameRegister (или rsp, если его нет).</summary>
        public int ReversePInvokeSlot;
        /// <summary>Место проверочного значения стека относительно rsp вызывающего.</summary>
        public int GsCookieSlot;
        /// <summary>Конец пролога; нужен вместе с ContextSlot или GsCookieSlot.</summary>
        public int PrologEnd;
        /// <summary>Начало эпилога; нужен вместе с GsCookieSlot.</summary>
        public int EpilogStart;
        /// <summary>Метод с funclet: места сообщает только верхний кадр.</summary>
        public bool ReportOnlyLeaf;

        // Места

        private Slot[] _slots = new Slot[64];
        private int _slotCount;
        private int[] _slotHash = new int[128];

        // Точки вызовов

        private Site[] _sites = new Site[64];
        private int _siteCount;
        private ulong[] _live = new ulong[256];
        private int _liveCount;
        private int[] _setSite = new int[64];
        private int[] _setOffset = new int[64];
        private int _setCount;
        private int[] _setHash = new int[128];

        // Прерываемые участки

        private CodeRange[] _ranges = new CodeRange[8];
        private int _rangeCount;
        private ulong[] _changeKeys = new ulong[128];
        private int[] _changeValues = new int[128];
        private int _changeCount;
        private int[] _outOffset = new int[128];
        /// <summary>Место, сдвинутое на бит, и признак «стало живым».</summary>
        private int[] _outSlot = new int[128];
        private int _outCount;
        private ulong[] _chunkKeys = new ulong[64];
        private int[] _chunkPointers = new int[64];

        // Рабочие множества

        private ulong[] _used = new ulong[8];
        private ulong[] _state = new ulong[8];
        private ulong[] _next = new ulong[8];
        private ulong[] _order = new ulong[64];
        private int[] _orderSlot = new int[64];
        /// <summary>Номер места в записанной таблице по номеру, выданному вызывающему.</summary>
        private int[] _newIndex = new int[64];

        private BitWriter _info1 = new BitWriter(512);
        private BitWriter _info2 = new BitWriter(512);

        public GcInfoEncoder() => Reset(0);

        public void Reset(int codeLength)
        {
            CodeLength = codeLength;
            FrameRegister = -1;
            OutgoingArea = 0;
            ContextSlot = NoSlot;
            ContextKind = GcContextKind.None;
            ReversePInvokeSlot = NoSlot;
            GsCookieSlot = NoSlot;
            PrologEnd = 0;
            EpilogStart = 0;
            ReportOnlyLeaf = false;
            _slotCount = 0;
            Array.Clear(_slotHash);
            _siteCount = 0;
            _liveCount = 0;
            _rangeCount = 0;
            _changeCount = 0;
        }

        public int SlotCount => _slotCount;

        /// <summary>Номер места для регистра; одинаковые запросы дают один номер.</summary>
        public int Register(Reg reg, GcSlotFlags flags = GcSlotFlags.None)
        {
            if (reg == Reg.RSP || (uint)reg > 15 || (flags & GcSlotFlags.Untracked) != 0)
                throw new ArgumentException("такого места в регистре не бывает");
            return AddSlot((int)reg, 0, (byte)((byte)flags | IsRegister));
        }

        /// <summary>Номер места в стеке.</summary>
        public int Stack(GcStackBase from, int offset, GcSlotFlags flags = GcSlotFlags.None)
        {
            if ((offset & 7) != 0)
                throw new ArgumentException("место в стеке не выровнено на 8");
            if (from == GcStackBase.Frame && FrameRegister < 0)
                throw new ArgumentException("место от регистра кадра, а он не задан");
            return AddSlot(offset, (byte)from, (byte)flags);
        }

        private int AddSlot(int place, byte from, byte flags)
        {
            int mask = _slotHash.Length - 1;
            int at = Hash(place, from, flags) & mask;
            while (_slotHash[at] != 0)
            {
                ref Slot old = ref _slots[_slotHash[at] - 1];
                if (old.Place == place && old.Base == from && old.Flags == flags)
                    return _slotHash[at] - 1;
                at = (at + 1) & mask;
            }

            if (_slotCount == _slots.Length)
                Array.Resize(ref _slots, _slotCount * 2);
            int id = _slotCount++;
            _slots[id].Place = place;
            _slots[id].Base = from;
            _slots[id].Flags = flags;
            _slotHash[at] = id + 1;

            if (_slotCount * 2 > _slotHash.Length)
            {
                _slotHash = new int[_slotHash.Length * 2];
                mask = _slotHash.Length - 1;
                for (int i = 0; i < _slotCount; i++)
                {
                    at = Hash(_slots[i].Place, _slots[i].Base, _slots[i].Flags) & mask;
                    while (_slotHash[at] != 0)
                        at = (at + 1) & mask;
                    _slotHash[at] = i + 1;
                }
            }
            return id;
        }

        private static int Hash(int place, byte from, byte flags) =>
            (int)((uint)((place >> 3) ^ (place << 9) ^ (from << 5) ^ (flags << 2)) * 0x9E3779B1u >> 12);

        /// <summary>
        /// Точка возврата из вызова: returnOffset — адрес сразу после call, live — биты живых мест
        /// по номерам. Места Untracked в множество не входят.
        /// </summary>
        public void SafePoint(int returnOffset, ReadOnlySpan<ulong> live)
        {
            if (returnOffset <= 0 || returnOffset >= CodeLength)
                throw new ArgumentException("точка возврата вне кода метода: после последнего call нужна инструкция");
            if (_siteCount > 0 && _sites[_siteCount - 1].Offset >= returnOffset)
                throw new ArgumentException("точки вызовов идут не по возрастанию");

            int words = live.Length;
            while (words > 0 && live[words - 1] == 0)
                words--;
            if (_siteCount == _sites.Length)
                Array.Resize(ref _sites, _siteCount * 2);
            if (_liveCount + words > _live.Length)
                Array.Resize(ref _live, Math.Max(_live.Length * 2, _liveCount + words));
            ref Site site = ref _sites[_siteCount++];
            site.Offset = returnOffset;
            site.Start = _liveCount;
            site.Words = words;
            live.Slice(0, words).CopyTo(_live.AsSpan(_liveCount));
            _liveCount += words;
        }

        /// <summary>Участок, где поток можно остановить на любой инструкции.</summary>
        public void Range(int start, int length)
        {
            int last = _rangeCount == 0 ? 0 : _ranges[_rangeCount - 1].Stop;
            if (length <= 0 || start < last || start + length > CodeLength)
                throw new ArgumentException("прерываемый участок вне метода или не по порядку");
            if (_rangeCount > 0 && start == last)
            {
                _ranges[_rangeCount - 1].Stop = start + length;
                return;
            }
            if (_rangeCount == _ranges.Length)
                Array.Resize(ref _ranges, _rangeCount * 2);
            _ranges[_rangeCount].Start = start;
            _ranges[_rangeCount++].Stop = start + length;
        }

        /// <summary>
        /// С адреса offset место живо или нет; только для прерываемых участков. Порядок вызовов по адресам
        /// не важен, для одного адреса и места действует последний.
        /// </summary>
        public void SetLive(int offset, int slot, bool live)
        {
            if ((uint)slot >= (uint)_slotCount || (_slots[slot].Flags & (byte)GcSlotFlags.Untracked) != 0 || offset < 0)
                throw new ArgumentException("неверное место или адрес");
            if (_changeCount == _changeKeys.Length)
            {
                Array.Resize(ref _changeKeys, _changeCount * 2);
                Array.Resize(ref _changeValues, _changeCount * 2);
            }
            _changeKeys[_changeCount] = (ulong)(uint)offset << 32 | (uint)slot;
            _changeValues[_changeCount] = _changeCount << 1 | (live ? 1 : 0);
            _changeCount++;
        }

        /// <summary>Всё, что передано после Reset, как есть. Вызывается до Finish: он сортирует перемены на месте.</summary>
        public void Describe(System.Text.Json.Utf8JsonWriter w)
        {
            if (FrameRegister >= 0)
                w.WriteNumber("frameRegister", FrameRegister);
            if (ReversePInvokeSlot != NoSlot)
                w.WriteNumber("reversePInvokeSlot", ReversePInvokeSlot);
            w.WriteBoolean("onlyLeaf", ReportOnlyLeaf);
            w.WriteStartArray("slots");
            for (int k = 0; k < _slotCount; k++)
            {
                ref Slot slot = ref _slots[k];
                w.WriteStartObject();
                if ((slot.Flags & IsRegister) != 0)
                {
                    w.WriteNumber("reg", slot.Place);
                }
                else
                {
                    w.WriteNumber("offset", slot.Place);
                    w.WriteString("base", ((GcStackBase)slot.Base).ToString());
                }
                if ((slot.Flags & (byte)GcSlotFlags.Interior) != 0)
                    w.WriteBoolean("interior", true);
                if ((slot.Flags & (byte)GcSlotFlags.Pinned) != 0)
                    w.WriteBoolean("pinned", true);
                if ((slot.Flags & (byte)GcSlotFlags.Untracked) != 0)
                    w.WriteBoolean("untracked", true);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("safePoints");
            for (int k = 0; k < _siteCount; k++)
            {
                ref Site site = ref _sites[k];
                w.WriteStartObject();
                w.WriteNumber("at", site.Offset);
                w.WriteStartArray("live");
                for (int n = 0; n < site.Words * 64; n++)
                {
                    if ((_live[site.Start + (n >> 6)] >> (n & 63) & 1) != 0)
                        w.WriteNumberValue(n);
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("ranges");
            for (int k = 0; k < _rangeCount; k++)
            {
                w.WriteStartObject();
                w.WriteNumber("from", _ranges[k].Start);
                w.WriteNumber("to", _ranges[k].Stop);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("changes");
            for (int k = 0; k < _changeCount; k++)
            {
                w.WriteStartObject();
                w.WriteNumber("at", (int)(_changeKeys[k] >> 32));
                w.WriteNumber("slot", (int)_changeKeys[k]);
                w.WriteBoolean("live", (_changeValues[k] & 1) != 0);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }

        /// <summary>Готовая запись; действительна до следующего Reset.</summary>
        public ReadOnlySpan<byte> Finish()
        {
            if (_siteCount > 0 && _rangeCount > 0)
                throw new InvalidOperationException("точки вызовов и прерываемые участки вместе не бывают");
            if (_changeCount > 0 && _rangeCount == 0)
                throw new InvalidOperationException("SetLive без прерываемых участков");
            if (CodeLength <= 0)
                throw new InvalidOperationException("пустой метод");

            _info1.Reset();
            _info2.Reset();
            int words = (_slotCount + 63) >> 6;
            if (words > _used.Length)
            {
                int size = Math.Max(words, _used.Length * 2);
                _used = new ulong[size];
                _state = new ulong[size];
                _next = new ulong[size];
            }
            _used.AsSpan(0, words).Clear();

            WriteHeader();
            CollectSets();
            CollectChanges(words);

            // Нужные места в порядке записи: регистры, стек, стек без слежения
            int used = 0;
            if (_order.Length < _slotCount)
            {
                _order = new ulong[_slots.Length];
                _orderSlot = new int[_slots.Length];
                _newIndex = new int[_slots.Length];
            }
            for (int i = 0; i < _slotCount; i++)
            {
                ref Slot slot = ref _slots[i];
                bool untracked = (slot.Flags & (byte)GcSlotFlags.Untracked) != 0;
                if (!untracked && (_used[i >> 6] >> i & 1) == 0)
                    continue;
                _order[used] = (ulong)(15 - (slot.Flags ^ (byte)GcSlotFlags.Untracked)) << 40
                    | (ulong)((uint)slot.Place ^ 0x80000000u) << 2 | slot.Base;
                _orderSlot[used++] = i;
            }
            MemoryExtensions.Sort(_order.AsSpan(0, used), _orderSlot.AsSpan(0, used));

            int registers = 0, stack = 0, free = 0;
            for (int i = 0; i < used; i++)
            {
                byte flags = _slots[_orderSlot[i]].Flags;
                _newIndex[_orderSlot[i]] = i;
                if ((flags & IsRegister) != 0)
                    registers++;
                else if ((flags & (byte)GcSlotFlags.Untracked) == 0)
                    stack++;
                else
                    free++;
            }

            WriteSlots(registers, stack, free);
            if (used == 0)
                return _info1.Done();

            int tracked = registers + stack;
            if (_siteCount > 0)
                WriteSites(tracked);
            else if (_rangeCount > 0)
                WriteChunks(tracked);

            if (_info2.BitCount == 0)
                return _info1.Done();
            _info1.Append(ref _info2);
            return _info1.Done();
        }

        private void WriteHeader()
        {
            bool hasContext = ContextSlot != NoSlot;
            bool hasCookie = GsCookieSlot != NoSlot;
            bool hasReverse = ReversePInvokeSlot != NoSlot;
            if (hasContext != (ContextKind != GcContextKind.None))
                throw new InvalidOperationException("место обобщённого контекста и его вид заданы не вместе");

            bool slim = !hasContext && !hasCookie && !hasReverse && !ReportOnlyLeaf && _rangeCount == 0
                && FrameRegister is -1 or (int)Reg.RBP;
            // Краткий заголовок не хранит OutgoingArea: читатель считает её пустой
            if (slim)
            {
                _info1.Write(FrameRegister >= 0 ? 2u : 0u, 2);
                _info1.WriteUnsigned((uint)CodeLength, 8);
            }
            else
            {
                uint bits = 1u
                    | (hasCookie ? 1u << 3 : 0)
                    | (uint)ContextKind << 5
                    | (FrameRegister >= 0 ? 1u << 7 : 0)
                    | (ReportOnlyLeaf ? 1u << 8 : 0)
                    | (hasReverse ? 1u << 10 : 0);
                _info1.Write(bits, 11);
                _info1.WriteUnsigned((uint)CodeLength, 8);

                if (hasContext || hasCookie)
                {
                    if (PrologEnd <= 0 || PrologEnd >= CodeLength)
                        throw new InvalidOperationException("неверный конец пролога");
                    _info1.WriteUnsigned((uint)PrologEnd - 1, 5);
                }
                if (hasCookie)
                {
                    if (EpilogStart < PrologEnd || EpilogStart > CodeLength)
                        throw new InvalidOperationException("неверное начало эпилога");
                    _info1.WriteUnsigned((uint)(CodeLength - EpilogStart), 3);
                    _info1.WriteSigned(GsCookieSlot >> 3, 6);
                }
                if (hasContext)
                    _info1.WriteSigned(ContextSlot >> 3, 6);
                if (FrameRegister >= 0)
                    _info1.WriteUnsigned((uint)FrameRegister ^ 5, 3);
                if (hasReverse)
                    _info1.WriteSigned(ReversePInvokeSlot >> 3, 6);
                if ((OutgoingArea & 7) != 0)
                    throw new InvalidOperationException("область аргументов не кратна 8");
                _info1.WriteUnsigned((uint)OutgoingArea >> 3, 3);
            }

            _info1.WriteUnsigned((uint)_siteCount, 2);
            if (!slim)
                _info1.WriteUnsigned((uint)_rangeCount, 1);

            int offsetBits = BitWriter.CeilLog2((uint)CodeLength);
            for (int i = 0; i < _siteCount; i++)
                _info1.Write((uint)_sites[i].Offset, offsetBits);

            int last = 0;
            for (int i = 0; i < _rangeCount; i++)
            {
                _info1.WriteUnsigned((uint)(_ranges[i].Start - last), 6);
                _info1.WriteUnsigned((uint)(_ranges[i].Stop - _ranges[i].Start - 1), 6);
                last = _ranges[i].Stop;
            }
        }

        /// <summary>Находит разные множества живых мест среди точек вызовов и объединяет их в _used.</summary>
        private void CollectSets()
        {
            _setCount = 0;
            if (_siteCount == 0)
                return;

            int size = (int)BitOperations.RoundUpToPowerOf2((uint)_siteCount * 2);
            if (_setHash.Length < size)
                _setHash = new int[size];
            else
                _setHash.AsSpan(0, size).Clear();
            if (_setSite.Length < _siteCount)
            {
                _setSite = new int[_sites.Length];
                _setOffset = new int[_sites.Length];
            }

            for (int i = 0; i < _siteCount; i++)
            {
                ref Site site = ref _sites[i];
                ReadOnlySpan<ulong> live = _live.AsSpan(site.Start, site.Words);
                ulong hash = 0;
                foreach (ulong word in live)
                    hash = (BitOperations.RotateLeft(hash, 5) ^ word) * 0x9E3779B97F4A7C15ul;
                int at = (int)(hash >> 33) & (size - 1);
                while (true)
                {
                    int set = _setHash[at] - 1;
                    if (set < 0)
                    {
                        _setSite[_setCount] = i;
                        _setHash[at] = ++_setCount;
                        site.Set = _setCount - 1;
                        if (live.Length > (_slotCount + 63) >> 6)
                            throw new InvalidOperationException("живо место, которого нет");
                        for (int k = 0; k < live.Length; k++)
                            _used[k] |= live[k];
                        break;
                    }
                    ref Site same = ref _sites[_setSite[set]];
                    if (live.SequenceEqual(_live.AsSpan(same.Start, same.Words)))
                    {
                        site.Set = set;
                        break;
                    }
                    at = (at + 1) & (size - 1);
                }
            }

            foreach (int i in new BitSet(_used.AsSpan(0, (_slotCount + 63) >> 6)))
            {
                if (i >= _slotCount || (_slots[i].Flags & (byte)GcSlotFlags.Untracked) != 0)
                    throw new InvalidOperationException("в точке вызова указано неверное место");
            }
        }

        /// <summary>
        /// Переводит изменения в смещения внутри склеенных участков и отбирает нужные места.
        /// Изменения в разрывах между участками сводятся к разнице на начале следующего.
        /// </summary>
        private void CollectChanges(int words)
        {
            _outCount = 0;
            if (_rangeCount == 0)
                return;

            MemoryExtensions.Sort(_changeKeys.AsSpan(0, _changeCount), _changeValues.AsSpan(0, _changeCount));
            // Для одинаковых адреса и места оставляем последнее слово вызывающего
            int kept = 0;
            for (int i = 0; i < _changeCount; i++)
            {
                if (kept > 0 && _changeKeys[kept - 1] == _changeKeys[i])
                    _changeValues[kept - 1] = Math.Max(_changeValues[kept - 1], _changeValues[i]);
                else
                {
                    _changeKeys[kept] = _changeKeys[i];
                    _changeValues[kept++] = _changeValues[i];
                }
            }

            Span<ulong> written = _state.AsSpan(0, words);
            Span<ulong> state = _next.AsSpan(0, words);
            written.Clear();
            state.Clear();
            int next = 0, before = 0;
            for (int r = 0; r < _rangeCount; r++)
            {
                int start = _ranges[r].Start, stop = _ranges[r].Stop;
                for (; next < kept && (int)(_changeKeys[next] >> 32) <= start; next++)
                    Set(state, (int)_changeKeys[next], (_changeValues[next] & 1) != 0);
                for (int w = 0; w < words; w++)
                {
                    for (ulong diff = state[w] ^ written[w]; diff != 0; diff &= diff - 1)
                    {
                        int slot = (w << 6) + BitOperations.TrailingZeroCount(diff);
                        Out(before, slot, Get(state, slot));
                    }
                }
                for (; next < kept && (int)(_changeKeys[next] >> 32) < stop; next++)
                {
                    int slot = (int)_changeKeys[next];
                    bool live = (_changeValues[next] & 1) != 0;
                    if (Get(state, slot) == live)
                        continue;
                    Set(state, slot, live);
                    Out((int)(_changeKeys[next] >> 32) - start + before, slot, live);
                }
                state.CopyTo(written);
                before += stop - start;
            }
        }

        private void Out(int offset, int slot, bool live)
        {
            if (_outCount == _outOffset.Length)
            {
                Array.Resize(ref _outOffset, _outCount * 2);
                Array.Resize(ref _outSlot, _outCount * 2);
            }
            _outOffset[_outCount] = offset;
            _outSlot[_outCount++] = slot << 1 | (live ? 1 : 0);
            _used[slot >> 6] |= 1ul << slot;
        }

        private void WriteSlots(int registers, int stack, int free)
        {
            if (registers > 0)
            {
                _info1.Write(1, 1);
                _info1.WriteUnsigned((uint)registers, 2);
            }
            else
                _info1.Write(0, 1);

            if (stack + free > 0)
            {
                _info1.Write(1, 1);
                _info1.WriteUnsigned((uint)stack, 2);
                _info1.WriteUnsigned((uint)free, 1);
            }
            else
                _info1.Write(0, 1);

            int last = 0;
            bool full = true;
            for (int i = 0; i < registers; i++)
            {
                ref Slot slot = ref _slots[_orderSlot[i]];
                if (full)
                {
                    _info1.WriteUnsigned((uint)slot.Place, 3);
                    _info1.Write(slot.Flags & 3u, 2);
                }
                else
                    _info1.WriteUnsigned((uint)(slot.Place - last - 1), 2);
                last = slot.Place;
                full = (slot.Flags & 3) != 0;
            }

            for (int i = registers; i < registers + stack + free; i++)
            {
                ref Slot slot = ref _slots[_orderSlot[i]];
                if (i == registers || i == registers + stack)
                    full = true;
                int place = slot.Place >> 3;
                _info1.Write(slot.Base, 2);
                if (full)
                {
                    _info1.WriteSigned(place, 6);
                    _info1.Write(slot.Flags & 3u, 2);
                }
                else
                    _info1.WriteUnsigned((uint)(place - last), 4);
                last = place;
                full = (slot.Flags & 3) != 0;
            }
        }

        private void WriteSites(int tracked)
        {
            // Сначала каждое разное множество отдельно, потом решаем, выгодны ли ссылки на них
            int words = (tracked + 63) >> 6;
            int largest = 0;
            for (int set = 0; set < _setCount; set++)
            {
                largest = _info2.BitCount;
                _setOffset[set] = largest;
                Load(set, words);
                WriteVector(_state.AsSpan(0, words), tracked);
            }

            int bits = largest < 2 ? 1 : BitWriter.CeilLog2((uint)largest + 1);
            long direct = (long)_siteCount * tracked;
            long indirect = BitWriter.SizeUnsigned((uint)bits, 3) + (long)_siteCount * bits + 7 + _info2.BitCount;
            if (indirect < direct)
            {
                _info1.Write(1, 1);
                _info1.WriteUnsigned((uint)bits - 1, 3);
                for (int i = 0; i < _siteCount; i++)
                    _info1.Write((uint)_setOffset[_sites[i].Set], bits);
                return;
            }

            _info2.Reset();
            _info1.Write(0, 1);
            int loaded = -1;
            for (int i = 0; i < _siteCount; i++)
            {
                if (_sites[i].Set != loaded)
                    Load(loaded = _sites[i].Set, words);
                WritePlain(ref _info1, _state, tracked);
            }
        }

        /// <summary>Множество с номером set в новой нумерации мест, в _state.</summary>
        private void Load(int set, int words)
        {
            Span<ulong> state = _state.AsSpan(0, words);
            state.Clear();
            ref Site site = ref _sites[_setSite[set]];
            for (int w = 0; w < site.Words; w++)
            {
                for (ulong bits = _live[site.Start + w]; bits != 0; bits &= bits - 1)
                    Set(state, _newIndex[(w << 6) + BitOperations.TrailingZeroCount(bits)], true);
            }
        }

        private void WriteChunks(int tracked)
        {
            int total = 0;
            for (int i = 0; i < _rangeCount; i++)
                total += _ranges[i].Stop - _ranges[i].Start;
            int chunks = (total + ChunkSize - 1) / ChunkSize;
            if (_chunkPointers.Length < chunks)
                _chunkPointers = new int[Math.Max(chunks, _chunkPointers.Length * 2)];
            Span<int> pointers = _chunkPointers.AsSpan(0, chunks);
            pointers.Clear();

            int words = (tracked + 63) >> 6;
            Span<ulong> state = _state.AsSpan(0, words);
            Span<ulong> could = _next.AsSpan(0, words);
            state.Clear();
            int largest = 0;
            for (int next = 0; next < _outCount;)
            {
                int chunk = _outOffset[next] / ChunkSize;
                state.CopyTo(could);
                int count = 0;
                for (; next < _outCount && _outOffset[next] / ChunkSize == chunk; next++)
                {
                    int slot = _newIndex[_outSlot[next] >> 1];
                    Set(could, slot, true);
                    Set(state, slot, (_outSlot[next] & 1) != 0);
                    if (count == _chunkKeys.Length)
                        Array.Resize(ref _chunkKeys, count * 2);
                    _chunkKeys[count++] = (ulong)(uint)slot << 32 | (uint)(_outOffset[next] % ChunkSize);
                }
                MemoryExtensions.Sort(_chunkKeys.AsSpan(0, count));

                pointers[chunk] = largest = _info2.BitCount + 1;
                WriteVector(could, tracked);
                foreach (int slot in new BitSet(could))
                    _info2.Write(Get(state, slot) ? 1u : 0u, 1);
                int at = 0;
                foreach (int slot in new BitSet(could))
                {
                    for (; at < count && (int)(_chunkKeys[at] >> 32) == slot; at++)
                    {
                        // Изменение на самой границе уже видно из соседних состояний
                        uint delta = (uint)_chunkKeys[at];
                        if (delta != 0)
                            _info2.Write(1 | delta << 1, 7);
                    }
                    _info2.Write(0, 1);
                }
            }

            int bits = BitWriter.CeilLog2((uint)largest + 1);
            _info1.WriteUnsigned((uint)bits, 3);
            if (bits != 0)
            {
                foreach (int pointer in pointers)
                    _info1.Write((uint)pointer, bits);
            }
        }

        private static void WritePlain(ref BitWriter to, ReadOnlySpan<ulong> set, int count)
        {
            for (int at = 0; count > 0; count -= 32, at += 32)
                to.Write((uint)(set[at >> 6] >> (at & 63)), Math.Min(count, 32));
        }

        /// <summary>Множество в _info2: битами или длинами серий, что короче.</summary>
        private void WriteVector(ReadOnlySpan<ulong> set, int count)
        {
            int plain = count + 1;
            if (plain > 2 + SkipBase + 1 + RunBase + 1)
            {
                int direct = 2, swapped = 2;
                for (int at = 0, live = 0; ; live ^= 1)
                {
                    int length = RunLength(set, at, count, live != 0);
                    direct += BitWriter.SizeUnsigned((uint)length, live != 0 ? RunBase : SkipBase);
                    swapped += BitWriter.SizeUnsigned((uint)length, live != 0 ? SkipBase : RunBase);
                    at += length + 1;
                    if (at > count)
                        break;
                }
                if (plain > direct || plain > swapped)
                {
                    bool swap = swapped < direct;
                    _info2.Write(swap ? 3u : 1u, 2);
                    for (int at = 0, live = 0; ; live ^= 1)
                    {
                        int length = RunLength(set, at, count, live != 0);
                        _info2.WriteUnsigned((uint)length, (live != 0) != swap ? RunBase : SkipBase);
                        at += length + 1;
                        if (at > count)
                            return;
                    }
                }
            }
            _info2.Write(0, 1);
            WritePlain(ref _info2, set, count);
        }

        /// <summary>Сколько мест подряд, начиная с at, имеют одно состояние.</summary>
        private static int RunLength(ReadOnlySpan<ulong> set, int at, int count, bool live)
        {
            int i = at;
            while (i < count)
            {
                ulong word = set[i >> 6];
                word = (live ? ~word : word) >> (i & 63);
                if (word != 0)
                {
                    i += BitOperations.TrailingZeroCount(word);
                    break;
                }
                i = (i | 63) + 1;
            }
            return Math.Min(i, count) - at;
        }

        private static bool Get(ReadOnlySpan<ulong> set, int at) => (set[at >> 6] >> at & 1) != 0;

        private static void Set(Span<ulong> set, int at, bool value)
        {
            if (value)
                set[at >> 6] |= 1ul << at;
            else
                set[at >> 6] &= ~(1ul << at);
        }

        /// <summary>Перебор номеров из множества по возрастанию.</summary>
        private ref struct BitSet
        {
            private readonly ReadOnlySpan<ulong> _words;
            private int _word;
            private ulong _left;

            public BitSet(ReadOnlySpan<ulong> words)
            {
                _words = words;
                _word = 0;
                _left = words.Length > 0 ? words[0] : 0;
                Current = -1;
            }

            public int Current { get; private set; }

            public readonly BitSet GetEnumerator() => this;

            public bool MoveNext()
            {
                while (_left == 0)
                {
                    if (++_word >= _words.Length)
                        return false;
                    _left = _words[_word];
                }
                Current = (_word << 6) + BitOperations.TrailingZeroCount(_left);
                _left &= _left - 1;
                return true;
            }
        }

        /// <summary>Поток битов, младшие вперёд.</summary>
        private struct BitWriter
        {
            private byte[] _bytes;
            private int _length;
            private ulong _pending;
            private int _pendingBits;

            public BitWriter(int size)
            {
                _bytes = new byte[size];
                _length = 0;
                _pending = 0;
                _pendingBits = 0;
            }

            public readonly int BitCount => _length * 8 + _pendingBits;

            public void Reset()
            {
                _length = 0;
                _pending = 0;
                _pendingBits = 0;
            }

            public void Write(uint value, int bits)
            {
                _pending |= (value & ((1ul << bits) - 1)) << _pendingBits;
                _pendingBits += bits;
                if (_pendingBits >= 32)
                {
                    if (_length + 8 > _bytes.Length)
                        Array.Resize(ref _bytes, _bytes.Length * 2);
                    MemoryMarshal.Write(_bytes.AsSpan(_length), (uint)_pending);
                    _length += 4;
                    _pending >>= 32;
                    _pendingBits -= 32;
                }
            }

            public void WriteUnsigned(uint value, int bits)
            {
                uint more = 1u << bits;
                while (value >= more)
                {
                    Write((value & (more - 1)) | more, bits + 1);
                    value >>= bits;
                }
                Write(value, bits + 1);
            }

            public void WriteSigned(int value, int bits)
            {
                uint more = 1u << bits;
                while (true)
                {
                    uint low = (uint)value & (more - 1);
                    value >>= bits;
                    if (value == ((low >> (bits - 1)) != 0 ? -1 : 0))
                    {
                        Write(low, bits + 1);
                        return;
                    }
                    Write(low | more, bits + 1);
                }
            }

            public static int SizeUnsigned(uint value, int bits)
            {
                int size = bits + 1;
                while ((value >>= bits) != 0)
                    size += bits + 1;
                return size;
            }

            public static int CeilLog2(uint value) => value <= 1 ? 0 : 32 - BitOperations.LeadingZeroCount(value - 1);

            /// <summary>Дописывает неполный байт нулями.</summary>
            public ReadOnlySpan<byte> Done()
            {
                if (_length + 8 > _bytes.Length)
                    Array.Resize(ref _bytes, _bytes.Length * 2);
                while (_pendingBits > 0)
                {
                    _bytes[_length++] = (byte)_pending;
                    _pending >>= 8;
                    _pendingBits -= 8;
                }
                _pending = 0;
                _pendingBits = 0;
                return _bytes.AsSpan(0, _length);
            }

            public void Append(ref BitWriter other)
            {
                Done();
                ReadOnlySpan<byte> tail = other.Done();
                int need = _length + tail.Length + 8;
                if (need > _bytes.Length)
                    Array.Resize(ref _bytes, Math.Max(need, _bytes.Length * 2));
                tail.CopyTo(_bytes.AsSpan(_length));
                _length += tail.Length;
            }
        }
    }
}
