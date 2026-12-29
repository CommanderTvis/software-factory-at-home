// Линейное распределение регистров по интервалам SSA с дырами и разрезанием (Wimmer, Franz, 2010).
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Sfah.Direct
{
    /// <summary>Где лежит значение: 0-15 регистры, 16-31 xmm, от 32 — места в кадре.</summary>
    internal struct Move
    {
        public int From, To;
        /// <summary>Для источника без места: константа или адрес. Ноль, если значение лежит в From.</summary>
        public int Leaf;
        public int Value;
        public Ty Ty;
        public int Next;
    }

    internal sealed class RegAlloc(Func f, Flow flow)
    {
        public const uint CallerGpr = 1u << 0 | 1u << 1 | 1u << 2 | 1u << 6 | 1u << 7 | 1u << 8 | 1u << 9 | 1u << 10;
        public const uint CalleeGpr = 1u << 3 | 1u << 12 | 1u << 13 | 1u << 14 | 1u << 15;
        public const uint AllGpr = CallerGpr | CalleeGpr;
        // xmm15 и r11 оставлены выпуску кода.
        public const uint AllXmm = 0x7FFFu << 16;
        public const int FirstSlot = 32, None = -1;
        private const int MaxLiveWords = 4 << 20;
        private const int Infinity = int.MaxValue / 2;

        private struct Range
        {
            public int Start, End, Next;
        }

        private struct Use
        {
            public int Pos, Next;
            public byte Rule;
        }

        internal struct Interval
        {
            public int Value;
            /// <summary>Первый интервал значения и следующий кусок после разреза.</summary>
            public int Parent, Child;
            public int First, FirstUse;
            public int Start, End;
            public int Loc;
            public int HintReg, HintA, HintB;
            public bool Xmm;
            public bool MustStack;
        }

        private readonly Func _f = f;
        private readonly Flow _flow = flow;
        private Range[] _ranges = new Range[1024];
        private Use[] _uses = new Use[2048];
        private int _rangeCount, _useCount;
        public Interval[] Intervals = new Interval[512];
        public int IntervalCount;
        /// <summary>Номер интервала значения; 0 — его нет.</summary>
        public int[] Of = [];
        /// <summary>Порядковый номер инструкции; позиция — четыре номера.</summary>
        public int[] Index = [];
        public Block[] Order;
        public int InsTotal;

        // Инструкции, которые портят регистры, по возрастанию.
        private int[] _clobberPos = new int[64];
        private uint[] _clobberMask = new uint[64];
        private int _clobberCount;

        public readonly List<(int Size, int End)> Slots = [];
        /// <summary>Место в кадре: сколько слов по 8 байтов до него.</summary>
        public readonly List<int> SlotWord = [];
        public int SlotWords;
        public uint UsedCallee;

        // Перемещения перед инструкцией (разрезы, затем рёбра) и после неё.
        public int[] Before = [], Edge = [], After = [], Start = [];
        public Move[] Moves = new Move[256];
        public int MoveCount;
        /// <summary>Интервалы, чьё место в кадре заполняется один раз при определении.</summary>
        public bool[] StoreAtDef = [];
        /// <summary>Номер инструкции, после которой эта запись стоит.</summary>
        public int[] StoreIndex = [];

        public void Run()
        {
            Reset();
            Number();
            Liveness();
            Build();
            Scan();
            Resolve();
        }

        private bool _filters;

        private void Reset()
        {
            _rangeCount = _useCount = IntervalCount = 1;
            _clobberCount = 0;
            MoveCount = 1;
            Slots.Clear();
            SlotWord.Clear();
            SlotWords = 0;
            UsedCallee = 0;
            _filters = _f.Eh.Exists(e => e.Kind == EhKind.Filter);
            if (Of.Length < _f.InsCount)
            {
                Of = new int[_f.InsCount * 2];
                Index = new int[_f.InsCount * 2];
            }
            else
            {
                Array.Clear(Of, 0, _f.InsCount);
            }
        }

        private void Number()
        {
            Order = _flow.Layout();
            if (_opAt.Length < _f.InsCount)
                _opAt = new Op[_f.InsCount * 2];
            int n = 0;
            foreach (Block b in Order)
            {
                b.From = n * 4;
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    _opAt[n] = _f.Ins[id].Op;
                    Index[id] = n++;
                }
                b.To = n * 4;
            }
            InsTotal = n;
            if (Before.Length < n + 1)
            {
                Before = new int[n * 2 + 16];
                Edge = new int[n * 2 + 16];
                After = new int[n * 2 + 16];
                Start = new int[n * 2 + 16];
            }
            else
            {
                Array.Clear(Before, 0, n + 1);
                Array.Clear(Edge, 0, n + 1);
                Array.Clear(After, 0, n + 1);
                Array.Clear(Start, 0, n + 1);
            }
        }

        // ---------- Живость ----------

        private int[] _global = [];
        private int _globals, _words;
        private readonly List<int> _globalValue = [];
        private ulong[] _in = [], _out = [], _use = [], _def = [];

        private bool HasValue(int id)
        {
            ref Ins i = ref _f.Ins[id];
            return i.Ty != Ty.Void && !i.Has(InsFlags.Folded);
        }

        private void Global(int id)
        {
            if (id != 0 && _global[id] == 0 && HasValue(id))
            {
                _global[id] = ++_globals;
                _globalValue.Add(id);
            }
        }

        private void Liveness()
        {
            if (_global.Length < _f.InsCount)
                _global = new int[_f.InsCount * 2];
            else
                Array.Clear(_global, 0, _f.InsCount);
            _globals = 0;
            _globalValue.Clear();
            Span<(int, byte)> small = stackalloc (int, byte)[32];
            foreach (Block b in Order)
            {
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    ref Ins i = ref _f.Ins[id];
                    if (i.Op == Op.Phi)
                    {
                        Global(id);
                        foreach (int arg in _f.Phi(id))
                            Global(arg);
                        continue;
                    }
                    if (i.Has(InsFlags.Folded))
                        continue;
                    int cap = UseList.Capacity(i);
                    var list = new UseList(_f, cap <= 32 ? small : new (int, byte)[cap]);
                    list.Collect(id);
                    foreach ((int v, _) in list.Items)
                    {
                        if (_f.Ins[v].Block != b.Id)
                            Global(v);
                    }
                }
            }
            _words = _globals + 63 >> 6;
            // Таблицы растут как квадрат длины метода. Таких методов единицы, и память на них не тратится.
            if ((long)_words * Order.Length > MaxLiveWords)
                throw new NotSupportedYet("слишком большой метод");
            int size = _words * Order.Length;
            if (_in.Length < size)
            {
                size *= 2;
                (_in, _out, _use, _def) = (new ulong[size], new ulong[size], new ulong[size], new ulong[size]);
            }
            else
            {
                Array.Clear(_in, 0, size);
                Array.Clear(_out, 0, size);
                Array.Clear(_use, 0, size);
                Array.Clear(_def, 0, size);
            }
            foreach (Block b in Order)
            {
                int row = b.Order * _words;
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    ref Ins i = ref _f.Ins[id];
                    if (i.Op != Op.Phi && !i.Has(InsFlags.Folded))
                    {
                        int cap = UseList.Capacity(i);
                        var list = new UseList(_f, cap <= 32 ? small : new (int, byte)[cap]);
                        list.Collect(id);
                        foreach ((int v, _) in list.Items)
                        {
                            int g = _global[v] - 1;
                            if (g >= 0 && (_def[row + (g >> 6)] >> (g & 63) & 1) == 0)
                                _use[row + (g >> 6)] |= 1UL << (g & 63);
                        }
                    }
                    int own = _global[id] - 1;
                    if (own >= 0)
                        _def[row + (own >> 6)] |= 1UL << (own & 63);
                }
            }
            // Аргументы Phi живы на выходе предшественника, но не на входе самого блока.
            foreach (Block b in Order)
            {
                for (int id = b.First; id != 0 && _f.Ins[id].Op == Op.Phi; id = _f.Ins[id].Next)
                {
                    Span<int> args = _f.Phi(id);
                    for (int p = 0; p < args.Length; p++)
                    {
                        int g = _global[args[p]] - 1;
                        if (g >= 0)
                            _out[_f.Blocks[b.Preds[p]].Order * _words + (g >> 6)] |= 1UL << (g & 63);
                    }
                }
            }
            bool changed = true;
            while (changed)
            {
                changed = false;
                for (int n = Order.Length - 1; n >= 0; n--)
                {
                    Block b = Order[n];
                    int row = n * _words;
                    if (_flow.Normal(b))
                    {
                        foreach (int s in b.Succ)
                        {
                            int next = _f.Blocks[s].Order * _words;
                            for (int w = 0; w < _words; w++)
                                _out[row + w] |= _in[next + w];
                        }
                    }
                    for (int w = 0; w < _words; w++)
                    {
                        ulong value = _use[row + w] | (_out[row + w] & ~_def[row + w]);
                        if (value != _in[row + w])
                        {
                            _in[row + w] = value;
                            changed = true;
                        }
                    }
                }
            }
        }

        // ---------- Интервалы ----------

        private int NewInterval(int value)
        {
            if (IntervalCount == Intervals.Length)
                Array.Resize(ref Intervals, IntervalCount * 2);
            Intervals[IntervalCount] = new Interval { Value = value, Loc = None, HintReg = None, Xmm = _f.Ins[value].Ty.IsXmm(), Start = Infinity };
            return IntervalCount++;
        }

        private int For(int value)
        {
            if (Of[value] == 0)
            {
                int n = NewInterval(value);
                Of[value] = n;
                Intervals[n].Parent = n;
            }
            return Of[value];
        }

        // Участки добавляются с конца, поэтому новый всегда первый в списке.
        private void AddRange(int interval, int start, int end)
        {
            ref Interval i = ref Intervals[interval];
            if (i.First != 0)
            {
                ref Range head = ref _ranges[i.First];
                if (head.Start <= end && start <= head.Start)
                {
                    head.Start = start;
                    head.End = Math.Max(head.End, end);
                    return;
                }
                if (start >= head.Start && end <= head.End)
                    return;
            }
            if (_rangeCount == _ranges.Length)
                Array.Resize(ref _ranges, _rangeCount * 2);
            _ranges[_rangeCount] = new Range { Start = start, End = end, Next = i.First };
            i.First = _rangeCount++;
        }

        private void AddUse(int interval, int pos, byte rule)
        {
            if (_useCount == _uses.Length)
                Array.Resize(ref _uses, _useCount * 2);
            ref Interval i = ref Intervals[interval];
            _uses[_useCount] = new Use { Pos = pos, Rule = rule, Next = i.FirstUse };
            i.FirstUse = _useCount++;
        }

        private void AddClobber(int pos, uint mask)
        {
            if (_clobberCount == _clobberPos.Length)
            {
                Array.Resize(ref _clobberPos, _clobberCount * 2);
                Array.Resize(ref _clobberMask, _clobberCount * 2);
            }
            _clobberPos[_clobberCount] = pos;
            _clobberMask[_clobberCount++] = mask;
        }

        private void Build()
        {
            Span<(int, byte)> small = stackalloc (int, byte)[32];
            for (int n = Order.Length - 1; n >= 0; n--)
            {
                Block b = Order[n];
                int row = n * _words;
                for (int w = 0; w < _words; w++)
                {
                    for (ulong bits = _out[row + w]; bits != 0; bits &= bits - 1)
                        AddRange(For(_globalValue[w * 64 + BitOperations.TrailingZeroCount(bits)]), b.From, b.To);
                }
                for (int id = b.Last; id != 0; id = _f.Ins[id].Prev)
                {
                    ref Ins i = ref _f.Ins[id];
                    int pos = Index[id] * 4;
                    if (i.Has(InsFlags.Folded))
                        continue;
                    if (i.Op == Op.Phi)
                    {
                        int phi = For(id);
                        // Все Phi определяются разом на входе в блок.
                        if (Intervals[phi].First == 0)
                            AddRange(phi, b.From, b.From + 2);
                        AddUse(phi, b.From, 0);
                        foreach (int arg in _f.Phi(id))
                        {
                            if (!HasValue(arg))
                                continue;
                            int from = For(arg);
                            Hint(phi, from);
                            Hint(from, phi);
                        }
                        continue;
                    }
                    if (i.Ty != Ty.Void)
                        Define(id, pos, ref i, b);
                    uint mask = Clobbers(ref i);
                    if (mask != 0)
                        AddClobber(pos + 1, mask);
                    int cap = UseList.Capacity(i);
                    var list = new UseList(_f, cap <= 32 ? small : new (int, byte)[cap]);
                    list.Collect(id);
                    foreach ((int v, byte rule) in list.Items)
                    {
                        int interval = For(v);
                        AddRange(interval, b.From, pos + ((rule & UseList.Late) != 0 ? 3 : 1));
                        AddUse(interval, pos, rule);
                    }
                    UseHints(ref i, id);
                }
            }
            Array.Reverse(_clobberPos, 0, _clobberCount);
            Array.Reverse(_clobberMask, 0, _clobberCount);
            for (int k = 1; k < IntervalCount; k++)
                Bounds(ref Intervals[k]);
        }

        private void Bounds(ref Interval i)
        {
            i.Start = i.First == 0 ? Infinity : _ranges[i.First].Start;
            int last = i.First;
            while (last != 0 && _ranges[last].Next != 0)
                last = _ranges[last].Next;
            i.End = last == 0 ? 0 : _ranges[last].End;
        }

        private void Define(int id, int pos, ref Ins i, Block b)
        {
            int interval = For(id);
            // Аргументы метода и половины результата вызова появляются вместе.
            int def = i.Op switch { Op.Param => b.From, Op.CatchArg => b.From, Op.RetHi => Index[i.A] * 4 + 2, _ => pos + 2 };
            ref Interval me = ref Intervals[interval];
            if (me.First == 0)
            {
                AddRange(interval, def, Math.Max(def, pos) + 2);
            }
            else
            {
                ref Range head = ref _ranges[me.First];
                if (head.Start <= def)
                    head.Start = def;
                else
                    AddRange(interval, def, head.Start);
            }
            AddUse(interval, def, UseList.Reg);
            switch (i.Op)
            {
                case Op.Param: me.HintReg = i.Imm >= 100 ? 16 + (int)(i.Imm - 100) : Abi.Gpr[i.Imm]; break;
                case Op.CatchArg: me.HintReg = (int)Reg.RDI; break;
                case Op.Call: me.HintReg = i.Ty.IsXmm() ? 16 : (int)Reg.RAX; break;
                case Op.RetHi:
                {
                    var call = (CallInfo)_f.Ins[i.A].Sym;
                    me.HintReg = i.Imm != 0 ? (int)Reg.RCX : Emitter.HighReg(call);
                    break;
                }
                case Op.TlsAddr: case Op.Div: case Op.DivU: case Op.MulOvfU: case Op.CmpXchg: me.HintReg = (int)Reg.RAX; break;
                case Op.Rem: case Op.RemU: case Op.MulHi: case Op.MulHiU: me.HintReg = (int)Reg.RDX; break;
                case Op.Mov: case Op.Trunc: case Op.Zext32: case Op.Sext32: case Op.Bits:
                case Op.Add: case Op.Sub: case Op.And: case Op.Or: case Op.Xor: case Op.Mul: case Op.Shl: case Op.Shr: case Op.Sar: case Op.Rol: case Op.Ror: case Op.Neg: case Op.Not:
                case Op.AddOvf: case Op.SubOvf: case Op.MulOvf: case Op.AddOvfU: case Op.SubOvfU: case Op.Bswap: case Op.Bswap16:
                case Op.FAdd: case Op.FSub: case Op.FMul: case Op.FDiv: case Op.FNeg: case Op.FAbs: case Op.Xchg: case Op.Xadd: case Op.Hw:
                {
                    int from = i.Op is Op.Xchg or Op.Xadd ? i.B : i.A;
                    if (from != 0 && HasValue(from) && _f.Ins[from].Ty.IsXmm() == i.Ty.IsXmm())
                    {
                        int source = For(from);
                        Hint(interval, source);
                        Hint(source, interval);
                    }
                    break;
                }
                case Op.Select:
                    if (HasValue(i.C))
                    {
                        int source = For(i.C);
                        Hint(interval, source);
                        Hint(source, interval);
                    }
                    break;
            }
        }

        private void Hint(int interval, int partner)
        {
            ref Interval i = ref Intervals[interval];
            if (i.HintA == 0)
                i.HintA = partner;
            else if (i.HintB == 0 && i.HintA != partner)
                i.HintB = partner;
        }

        private void HintFixed(int value, int reg)
        {
            if (value != 0 && HasValue(value) && Intervals[For(value)].HintReg == None)
                Intervals[For(value)].HintReg = reg;
        }

        private void UseHints(ref Ins i, int id)
        {
            switch (i.Op)
            {
                case Op.Call:
                {
                    var call = (CallInfo)i.Sym;
                    for (int k = 0; k < call.ArgCount; k++)
                    {
                        ref CallArg arg = ref call.Args[k];
                        if (arg.Place == ArgPlace.Gpr)
                            HintFixed(arg.Val, Abi.Gpr[arg.Loc]);
                        else if (arg.Place == ArgPlace.Xmm)
                            HintFixed(arg.Val, 16 + arg.Loc);
                    }
                    HintFixed(call.TargetVal, (int)Reg.RAX);
                    return;
                }
                case Op.Ret:
                    if (i.A != 0)
                        HintFixed(i.A, _f.Ins[i.A].Ty.IsXmm() ? 16 : (int)Reg.RAX);
                    if (i.B != 0)
                        HintFixed(i.B, Emitter.HighReg(_f));
                    HintFixed(i.C, (int)Reg.RCX);
                    return;
                case Op.StoreRef:
                    HintFixed(i.C, (int)Reg.RSI);
                    return;
                case Op.Shl: case Op.Shr: case Op.Sar: case Op.Rol: case Op.Ror:
                    HintFixed(i.B, (int)Reg.RCX);
                    return;
                case Op.Div: case Op.DivU: case Op.Rem: case Op.RemU: case Op.MulHi: case Op.MulHiU: case Op.MulOvfU:
                    HintFixed(i.A, (int)Reg.RAX);
                    return;
                case Op.CmpXchg:
                    HintFixed(i.C, (int)Reg.RAX);
                    return;
            }
        }

        /// <summary>Какие регистры портит сама инструкция, не считая результата.</summary>
        public uint Clobbers(ref Ins i)
        {
            const uint rax = 1, rcx = 2, rdx = 4, rsi = 64, rdi = 128, r10 = 1u << 10;
            if (i.Op == Op.Switch)
                return rax;
            switch (i.Op)
            {
                case Op.Call:
                    return ((CallInfo)i.Sym).KillAll || ((CallInfo)i.Sym).PInvokeBegin ? AllGpr | AllXmm : CallerGpr | AllXmm;
                case Op.TlsAddr: case Op.GcPoll:
                    return CallerGpr | AllXmm;
                case Op.StoreRef:
                    return rdi | rsi | r10;
                case Op.CopyBlk:
                    return Emitter.CopyClobbers(_f, i);
                case Op.ZeroBlk:
                    return i.Imm > Emitter.InlineZero ? rdi | rcx | rax : 0;
                case Op.Div: case Op.DivU: case Op.Rem: case Op.RemU: case Op.MulHi: case Op.MulHiU: case Op.MulOvfU:
                    return rax | rdx;
                case Op.Shl: case Op.Shr: case Op.Sar: case Op.Rol: case Op.Ror:
                    return _f.Ins[i.B].Op == Op.Const && _f.Ins[i.B].Has(InsFlags.Folded) ? 0 : rcx;
                case Op.Hw:
                    return Hw.Form(i) == HwForm.Divide ? rax | rdx : 0;
                case Op.CmpXchg:
                    return rax;
                case Op.LocAlloc:
                    return rdi | rcx | rax;
                default:
                    return 0;
            }
        }

        // ---------- Сканирование ----------

        private readonly PriorityQueue<int, (int, int)> _heap = new();
        private readonly List<int> _active = [], _inactive = [];
        private readonly int[] _free = new int[32], _next = new int[32];

        private bool Covers(int interval, int pos)
        {
            for (int r = Intervals[interval].First; r != 0; r = _ranges[r].Next)
            {
                if (pos < _ranges[r].Start)
                    return false;
                if (pos < _ranges[r].End)
                    return true;
            }
            return false;
        }

        // Первая позиция, где живы оба.
        private int Meet(int a, int b)
        {
            int x = Intervals[a].First, y = Intervals[b].First;
            while (x != 0 && y != 0)
            {
                ref Range p = ref _ranges[x];
                ref Range q = ref _ranges[y];
                if (p.End <= q.Start)
                    x = p.Next;
                else if (q.End <= p.Start)
                    y = q.Next;
                else
                    return Math.Max(p.Start, q.Start);
            }
            return Infinity;
        }

        private int FirstClobber(int pos)
        {
            int lo = 0, hi = _clobberCount;
            while (lo < hi)
            {
                int mid = lo + hi >> 1;
                // Порча результата в той же инструкции тоже мешает: позиция +2 проверяется против +1.
                if (_clobberPos[mid] + 2 <= pos)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }

        private void Scan()
        {
            if (_slotOf.Length < IntervalCount)
                _slotOf = new int[IntervalCount * 2];
            else
                Array.Clear(_slotOf, 0, IntervalCount);
            _heap.Clear();
            _active.Clear();
            _inactive.Clear();
            for (int k = 1; k < IntervalCount; k++)
            {
                if (Intervals[k].First != 0)
                    _heap.Enqueue(k, (Intervals[k].Start, k));
            }
            int guard = 0, limit = IntervalCount * 40 + 10000;
            while (_heap.TryDequeue(out int cur, out _))
            {
                if (++guard > limit)
                    throw new NotSupportedYet("распределение регистров не сошлось");
                int pos = Intervals[cur].Start;
                for (int k = _active.Count - 1; k >= 0; k--)
                {
                    int it = _active[k];
                    if (Intervals[it].End <= pos)
                        Drop(_active, k);
                    else if (!Covers(it, pos))
                    {
                        _inactive.Add(it);
                        Drop(_active, k);
                    }
                }
                for (int k = _inactive.Count - 1; k >= 0; k--)
                {
                    int it = _inactive[k];
                    if (Intervals[it].End <= pos)
                        Drop(_inactive, k);
                    else if (Covers(it, pos))
                    {
                        _active.Add(it);
                        Drop(_inactive, k);
                    }
                }
                if (Intervals[cur].MustStack || Wasted(cur, pos) || !TryFree(cur, pos) && !Blocked(cur, pos))
                    Spill(cur, pos);
                else
                    _active.Add(cur);
            }
        }

        // Остаток значения вернулся бы в регистр, а вызов испортил бы его раньше первого чтения: до чтения значению место в кадре.
        private bool Wasted(int cur, int pos)
        {
            ref Interval me = ref Intervals[cur];
            if (me.Parent == cur || (pos & 3) != 0)
                return false;
            int use = NextUse(cur, pos, 0);
            if (use <= pos + 1)
                return false;
            uint allowed = me.Xmm ? AllXmm : AllGpr, left = allowed;
            foreach (int it in _active)
                left &= ~(1u << Intervals[it].Loc);
            if (left == 0)
                return false;
            Array.Fill(_free, Infinity);
            Clobbered(cur, _free, allowed);
            foreach (int it in _inactive)
            {
                int reg = Intervals[it].Loc;
                if (Intervals[it].Xmm == me.Xmm && (left >> reg & 1) != 0)
                    _free[reg] = Math.Min(_free[reg], Meet(it, cur));
            }
            for (; left != 0; left &= left - 1)
            {
                if (_free[BitOperations.TrailingZeroCount(left)] > use)
                    return false;
            }
            return true;
        }

        private static void Drop(List<int> list, int at)
        {
            list[at] = list[^1];
            list.RemoveAt(list.Count - 1);
        }

        private bool TryFree(int cur, int pos)
        {
            ref Interval me = ref Intervals[cur];
            uint allowed = me.Xmm ? AllXmm : AllGpr;
            Array.Fill(_free, 0);
            for (uint m = allowed; m != 0; m &= m - 1)
                _free[BitOperations.TrailingZeroCount(m)] = Infinity;
            foreach (int it in _active)
                _free[Intervals[it].Loc] = 0;
            foreach (int it in _inactive)
            {
                int reg = Intervals[it].Loc;
                if (_free[reg] == 0 || Intervals[it].Xmm != me.Xmm)
                    continue;
                int at = Meet(it, cur);
                if (at < _free[reg])
                    _free[reg] = at;
            }
            Clobbered(cur, _free, allowed);

            int end = me.End, best = -1;
            // Подсказки: регистр партнёра по копированию, затем регистр соглашения о вызовах.
            Span<int> hints = [Location(me.HintA, me.Xmm), me.HintReg, Location(me.HintB, me.Xmm)];
            foreach (int hint in hints)
            {
                if (hint >= 0 && hint < 32 && (allowed >> hint & 1) != 0 && _free[hint] >= end)
                {
                    best = hint;
                    break;
                }
            }
            if (best < 0)
            {
                int most = 0;
                for (uint m = allowed; m != 0; m &= m - 1)
                {
                    int reg = BitOperations.TrailingZeroCount(m);
                    int free = Math.Min(_free[reg], end);
                    // При равенстве лучше регистр, который не надо сохранять в прологе.
                    if (free > most || (free == most && best >= 0 && Costs(reg) < Costs(best)))
                    {
                        most = free;
                        best = reg;
                    }
                }
                foreach (int hint in hints)
                {
                    if (hint is >= 0 and < 32 && (allowed >> hint & 1) != 0 && _free[hint] >= most && most > 0)
                    {
                        best = hint;
                        break;
                    }
                }
                if (Steal(cur, pos, Math.Max(most, pos + 1)))
                    return true;
                if (best < 0 || most <= pos + 1)
                    return false;
                if (most < end)
                {
                    // Регистр свободен только до середины: остаток распределяется заново.
                    if (!SplitBefore(cur, pos, _free[best], out bool possible) && !possible)
                        return false;
                }
            }
            Intervals[cur].Loc = best;
            if ((CalleeGpr >> best & 1) != 0 && best < 16)
                UsedCallee |= 1u << best;
            return true;
        }

        // Сколько раз остаток интервала начиная с pos пришлось бы читать из кадра.
        private double Cost(int interval, int pos)
        {
            double cost = 0;
            int left = 64;
            for (int u = Intervals[interval].FirstUse; u != 0 && left > 0; u = _uses[u].Next)
            {
                if (_uses[u].Pos < pos)
                    continue;
                cost += Weight(BlockOf(_uses[u].Pos));
                left--;
            }
            return cost;
        }

        /// <summary>
        /// Свободный регистр есть только до limit, а дальше значение читают в цикле. Если какой-то регистр до самого конца занят
        /// тем, что читают намного реже, в кадр уходит прежний хозяин.
        /// </summary>
        private bool Steal(int cur, int pos, int limit)
        {
            ref Interval me = ref Intervals[cur];
            if (limit >= me.End)
                return false;
            double mine = Cost(cur, limit);
            if (mine < 8)
                return false;
            uint allowed = me.Xmm ? AllXmm : AllGpr, held = 0;
            var until = _next;
            Array.Fill(until, Infinity);
            Clobbered(cur, until, allowed);
            foreach (int it in _inactive)
            {
                if (Intervals[it].Xmm == me.Xmm && Meet(it, cur) != Infinity)
                    until[Intervals[it].Loc] = 0;
            }
            double least = mine / 2;
            int victim = 0;
            foreach (int it in _active)
            {
                int reg = Intervals[it].Loc;
                if (Intervals[it].Xmm != me.Xmm || until[reg] < me.End || (held >> reg & 1) != 0)
                    continue;
                held |= 1u << reg;
                if (Intervals[it].Start >= (pos & ~3) || NextUse(it, pos & ~3, 0) <= pos + 1)
                    continue;
                double cost = Cost(it, pos);
                if (cost < least)
                {
                    least = cost;
                    victim = it;
                }
            }
            if (victim == 0)
                return false;
            me.Loc = Intervals[victim].Loc;
            _active.Remove(victim);
            Evict(victim, pos);
            return true;
        }

        private int Costs(int reg)
        {
            if (reg >= 16 || (CalleeGpr >> reg & 1) == 0)
                return 0;
            return (UsedCallee >> reg & 1) != 0 ? 1 : 2;
        }

        private int Location(int partner, bool xmm)
        {
            if (partner == 0 || Intervals[partner].Xmm != xmm)
                return -1;
            int loc = Intervals[partner].Loc;
            return loc is >= 0 and < 32 ? loc : -1;
        }

        private void Clobbered(int cur, int[] until, uint allowed)
        {
            ref Interval me = ref Intervals[cur];
            int k = FirstClobber(me.Start);
            uint left = allowed;
            int use = me.FirstUse;
            for (int r = me.First; r != 0 && left != 0; r = _ranges[r].Next)
            {
                ref Range range = ref _ranges[r];
                while (k < _clobberCount && _clobberPos[k] + 2 <= range.Start)
                    k++;
                for (; k < _clobberCount && _clobberPos[k] < range.End && left != 0; k++)
                {
                    // Участок порчи — [p, p+2). Результат самой инструкции начинается с p+1 и вправе занять испорченный регистр у вызовов и делений.
                    bool result = range.Start == _clobberPos[k] + 1;
                    if (result && !BlocksResult(_clobberPos[k] >> 2))
                        continue;
                    // Операнд, который читают поздно, портить нельзя: регистр не годится уже с начала инструкции.
                    int at = _clobberPos[k] - 1;
                    while (use != 0 && _uses[use].Pos < at)
                        use = _uses[use].Next;
                    bool late = false;
                    for (int u = use; u != 0 && _uses[u].Pos == at; u = _uses[u].Next)
                        late |= (_uses[u].Rule & UseList.Late) != 0;
                    uint hit = _clobberMask[k] & left;
                    left &= ~hit;
                    for (; hit != 0; hit &= hit - 1)
                    {
                        int reg = BitOperations.TrailingZeroCount(hit);
                        until[reg] = Math.Min(until[reg], Math.Max(late ? at : at + 1, me.Start));
                    }
                }
            }
        }

        // Сдвиг на переменное число: счётчик в rcx нужен, когда результат уже пишется.
        private bool BlocksResult(int index)
        {
            Op op = _opAt[index];
            return op is Op.Shl or Op.Shr or Op.Sar or Op.Rol or Op.Ror or Op.LocAlloc;
        }

        private Op[] _opAt = [];

        /// <summary>Разрезает интервал не позже limit. possible — правда, если до limit резать нельзя, но кусок и так кончается раньше.</summary>
        private bool SplitBefore(int cur, int from, int limit, out bool possible)
        {
            possible = false;
            // Порча посреди инструкции: чтение в ней самой ещё видит регистр, остаток уходит в кадр.
            if ((limit & 3) == 1)
            {
                int at = limit;
                int block = Best(from + 1, limit - 1, out int depth);
                if (block > from && depth < Loop(limit))
                    at = block;
                if (at <= from)
                    return false;
                int child = Split(cur, at);
                // За дырой кусок начинается позже, уже своим определением: ему место в регистре.
                if ((at & 3) == 1 && Intervals[child].First != 0 && Intervals[child].Start == at)
                    Intervals[child].MustStack = true;
                Queue(child);
                return true;
            }
            int place = Best(from + 1, limit);
            if (place <= from)
                return false;
            Queue(Split(cur, place));
            return true;
        }

        private void Queue(int interval)
        {
            if (Intervals[interval].First != 0)
                _heap.Enqueue(interval, (Intervals[interval].Start, interval));
        }

        private Block BlockOf(int pos)
        {
            int lo = 0, hi = Order.Length - 1;
            while (lo < hi)
            {
                int mid = lo + hi + 1 >> 1;
                if (Order[mid].From <= pos)
                    lo = mid;
                else
                    hi = mid - 1;
            }
            return Order[lo];
        }

        private int Loop(int pos)
        {
            Block b = BlockOf(pos);
            return b.Cold ? -1 : b.LoopDepth;
        }

        private int Best(int from, int limit) => Best(from, limit, out _);

        /// <summary>
        /// Лучшее место разреза в (from, limit]: граница блоков с наименьшей вложенностью циклов, иначе как можно позже. Кратно четырём.
        /// На границе перемещение ложится на ребро, поэтому вход в цикл стоит столько же, сколько блок перед ним.
        /// </summary>
        private int Best(int from, int limit, out int depth)
        {
            depth = int.MaxValue;
            int last = limit & ~3;
            if (last < from)
                return -1;
            Block end = BlockOf(last), start = BlockOf(from);
            depth = Depth(end);
            if (end == start)
                return last;
            int best = last;
            for (int k = end.Order; k > start.Order; k--)
            {
                int d = Math.Min(Depth(Order[k]), Depth(Order[k - 1]));
                if (d < depth || (d == depth && best == last && k == end.Order))
                {
                    depth = d;
                    best = Order[k].From;
                }
            }
            return best;
        }

        private static int Depth(Block b) => b.Cold ? -1 : b.LoopDepth;

        /// <summary>Отрезает от интервала всё начиная с pos.</summary>
        private int Split(int cur, int pos)
        {
            int child = NewInterval(Intervals[cur].Value);
            ref Interval a = ref Intervals[cur];
            ref Interval b = ref Intervals[child];
            b.Parent = a.Parent;
            b.Child = a.Child;
            a.Child = child;
            (b.HintReg, b.HintA, b.HintB) = (a.HintReg, a.HintA, a.HintB);
            int prev = 0, r = a.First;
            while (r != 0 && _ranges[r].End <= pos)
            {
                prev = r;
                r = _ranges[r].Next;
            }
            if (r != 0 && _ranges[r].Start < pos)
            {
                if (_rangeCount == _ranges.Length)
                    Array.Resize(ref _ranges, _rangeCount * 2);
                _ranges[_rangeCount] = new Range { Start = pos, End = _ranges[r].End, Next = _ranges[r].Next };
                _ranges[r].End = pos;
                _ranges[r].Next = 0;
                b.First = _rangeCount++;
            }
            else
            {
                b.First = r;
                if (prev != 0)
                    _ranges[prev].Next = 0;
                else
                    a.First = 0;
            }
            int use = a.FirstUse, before = 0;
            while (use != 0 && _uses[use].Pos < pos)
            {
                before = use;
                use = _uses[use].Next;
            }
            b.FirstUse = use;
            if (before != 0)
                _uses[before].Next = 0;
            else
                a.FirstUse = 0;
            Bounds(ref a);
            Bounds(ref b);
            return child;
        }

        private int NextUse(int interval, int pos, byte rule)
        {
            for (int u = Intervals[interval].FirstUse; u != 0; u = _uses[u].Next)
            {
                if (_uses[u].Pos >= pos && (_uses[u].Rule & rule) == rule)
                    return _uses[u].Pos;
            }
            return Infinity;
        }

        /// <summary>Свободных нет: вытесняется тот, кто понадобится позже всех. Ложь — вытесняется сам интервал.</summary>
        private bool Blocked(int cur, int pos)
        {
            ref Interval me = ref Intervals[cur];
            uint allowed = me.Xmm ? AllXmm : AllGpr;
            var fixedAt = _free;
            Array.Fill(fixedAt, 0);
            Array.Fill(_next, 0);
            for (uint m = allowed; m != 0; m &= m - 1)
                fixedAt[BitOperations.TrailingZeroCount(m)] = _next[BitOperations.TrailingZeroCount(m)] = Infinity;
            Clobbered(cur, fixedAt, allowed);
            foreach (int it in _active)
            {
                int reg = Intervals[it].Loc;
                // Нельзя вытеснить то, что читает эта же инструкция или что только что определено.
                int next = NextUse(it, pos & ~3, 0);
                if (Intervals[it].Start >= (pos & ~3))
                    next = pos;
                _next[reg] = Math.Min(_next[reg], next);
            }
            foreach (int it in _inactive)
            {
                int reg = Intervals[it].Loc;
                if (Intervals[it].Xmm == me.Xmm && Meet(it, cur) != Infinity)
                    _next[reg] = Math.Min(_next[reg], NextUse(it, pos, 0));
            }
            int must = NextUse(cur, pos, UseList.Reg), any = NextUse(cur, pos, 0);
            int best = -1, far = -1;
            for (uint m = allowed; m != 0; m &= m - 1)
            {
                int reg = BitOperations.TrailingZeroCount(m);
                int value = Math.Min(_next[reg], fixedAt[reg]);
                if (value > far)
                {
                    far = value;
                    best = reg;
                }
            }
            if (far <= any && must > pos + 2 && must != pos || far <= pos + 1)
            {
                if (must > pos + 1)
                    return false;
                best = Newcomer(cur, pos, fixedAt);
                if (best < 0)
                    throw new NotSupportedYet("не хватает регистров");
            }
            if (fixedAt[best] < me.End)
            {
                if (!SplitBefore(cur, pos, fixedAt[best], out _))
                    return false;
            }
            Intervals[cur].Loc = best;
            if (best < 16 && (CalleeGpr >> best & 1) != 0)
                UsedCallee |= 1u << best;
            // Прежние хозяева уступают регистр с этой точки.
            for (int k = _active.Count - 1; k >= 0; k--)
            {
                int it = _active[k];
                if (Intervals[it].Loc != best)
                    continue;
                Drop(_active, k);
                Evict(it, pos);
            }
            for (int k = _inactive.Count - 1; k >= 0; k--)
            {
                int it = _inactive[k];
                if (Intervals[it].Loc != best || Meet(it, cur) == Infinity)
                    continue;
                Drop(_inactive, k);
                Evict(it, pos);
            }
            return true;
        }

        /// <summary>
        /// Все регистры заняты кусками, которые начались на входе в этот же блок, и результат первой инструкции положить некуда.
        /// Такой кусок можно целиком отправить в кадр, если сама инструкция его не читает: пересылки на входе ещё не расставлены.
        /// </summary>
        private int Newcomer(int cur, int pos, int[] fixedAt)
        {
            int start = pos & ~3, best = -1, far = pos + 1;
            if (start == pos)
                return -1;
            foreach (int it in _active)
            {
                int reg = Intervals[it].Loc, next = NextUse(it, start, 0);
                if (Intervals[it].Xmm != Intervals[cur].Xmm || Intervals[it].Start != start || next <= far || fixedAt[reg] < Intervals[cur].End)
                    continue;
                bool shared = false;
                foreach (int other in _inactive)
                    shared |= Intervals[other].Loc == reg && Meet(other, cur) != Infinity;
                if (shared)
                    continue;
                far = next;
                best = reg;
            }
            return best;
        }

        // Остаток вытесненного: в кадр до ближайшего использования, дальше заново.
        private void Evict(int it, int pos)
        {
            int at = (pos & 3) == 0 ? pos : pos & ~3;
            // Инструкция в середине: читать она ещё должна из регистра, если читает.
            if ((pos & 3) != 0 && NextUse(it, at, 0) == at)
                at = pos & ~3 | 1;
            if (at == Intervals[it].Start && NextUse(it, at, 0) > pos + 1)
            {
                SpillNow(it, pos);
                return;
            }
            if (at <= Intervals[it].Start)
                throw new NotSupportedYet("не хватает регистров для одной инструкции");
            // Лучше вытеснить раньше, если это вынесет запись из цикла.
            int last = Intervals[it].Start;
            for (int u = Intervals[it].FirstUse; u != 0 && _uses[u].Pos < at; u = _uses[u].Next)
                last = Math.Max(last, _uses[u].Pos + 1);
            int early = Best(last + 1, at, out int depth);
            if (early > last && early < at && depth < Loop(at))
                at = early;
            int child = Split(it, at);
            if (Intervals[child].First == 0)
                return;
            if (Intervals[child].Start > pos)
            {
                // Остаток начинается за дырой, определением или новым блоком: для него регистр ищется в свой черёд.
                Queue(child);
                return;
            }
            SpillNow(child, pos);
        }

        private void Spill(int cur, int pos)
        {
            SpillNow(cur, pos);
        }

        // Место в кадре до следующего чтения; перед ним — попытка вернуться в регистр.
        private void SpillNow(int cur, int pos)
        {
            int start = Intervals[cur].Start;
            Intervals[cur].Loc = Slot(cur);
            Intervals[cur].MustStack = false;
            int next = Infinity;
            for (int u = Intervals[cur].FirstUse; u != 0; u = _uses[u].Next)
            {
                if (_uses[u].Pos <= start + 1 && (_uses[u].Rule & UseList.Reg) == 0)
                    continue;
                next = _uses[u].Pos;
                break;
            }
            if (next == Infinity)
                return;
            int at = next & ~3;
            if (at <= start)
            {
                if ((start & 3) == 0 && at == start)
                    throw new NotSupportedYet("регистр нужен сразу");
                return;
            }
            int place = Best(Math.Max(start, pos) + 1, at);
            // Возвращать в регистр надо не раньше, чем в том же блоке, если блок не глубже.
            if (place <= start)
                place = at;
            Queue(Split(cur, place));
        }

        private int Slot(int cur)
        {
            int parent = Intervals[cur].Parent;
            if (_slotOf.Length <= parent)
                Array.Resize(ref _slotOf, Math.Max(parent + 1, _slotOf.Length * 2));
            if (_slotOf[parent] != 0)
                return _slotOf[parent] - 1 + FirstSlot;
            int size = _f.Ins[Intervals[cur].Value].Ty switch { Ty.V128 => 2, Ty.V256 => 4, Ty.V512 => 8, _ => 1 };
            int start = Intervals[parent].Start, end = 0;
            for (int k = parent; k != 0; k = Intervals[k].Child)
            {
                if (Intervals[k].First == 0)
                    continue;
                start = Math.Min(start, Intervals[k].Start);
                end = Math.Max(end, Intervals[k].End);
            }
            // Фильтр работает, пока тело метода ещё живо: общих мест у них быть не должно.
            for (int k = 0; k < Slots.Count && !_filters; k++)
            {
                if (Slots[k].Size == size && Slots[k].End <= start)
                {
                    Slots[k] = (size, end);
                    _slotOf[parent] = k + 1;
                    return k + FirstSlot;
                }
            }
            Slots.Add((size, end));
            SlotWord.Add(SlotWords);
            SlotWords += size;
            _slotOf[parent] = Slots.Count;
            return Slots.Count - 1 + FirstSlot;
        }

        private int[] _slotOf = new int[512];

        // ---------- Стыки ----------

        /// <summary>Где значение лежит в этой позиции.</summary>
        public int At(int value, int pos)
        {
            for (int k = Of[value]; k != 0; k = Intervals[k].Child)
            {
                ref Interval i = ref Intervals[k];
                if (i.First != 0 && pos >= i.Start && pos < i.End && Covers(k, pos))
                    return i.Loc;
            }
            // Значение могло умереть внутри той же инструкции: берём последний кусок до неё.
            int last = None;
            for (int k = Of[value]; k != 0; k = Intervals[k].Child)
            {
                if (Intervals[k].First != 0 && Intervals[k].Start <= pos)
                    last = Intervals[k].Loc;
            }
            return last;
        }

        private void AddMove(int[] where, int index, int value, int from, int to, int leaf)
        {
            if (MoveCount == Moves.Length)
                Array.Resize(ref Moves, MoveCount * 2);
            Moves[MoveCount] = new Move { Value = value, From = from, To = to, Leaf = leaf, Ty = _f.Ins[value].Ty, Next = where[index] };
            where[index] = MoveCount++;
        }

        private static double Weight(Block b) => b.Cold ? 0.01 : Math.Pow(8, Math.Min(b.LoopDepth, 6));

        private double[] _stores = [];

        private void Resolve()
        {
            if (StoreAtDef.Length < IntervalCount)
            {
                StoreAtDef = new bool[IntervalCount * 2];
                StoreIndex = new int[IntervalCount * 2];
                _stores = new double[IntervalCount * 2];
            }
            Array.Clear(StoreAtDef, 0, IntervalCount);
            Array.Clear(_stores, 0, IntervalCount);
            // Сначала разрезы внутри блоков, потом рёбра графа.
            for (int k = 1; k < IntervalCount; k++)
            {
                if (Intervals[k].Parent != k || Intervals[k].Child == 0)
                    continue;
                int from = k;
                for (int to = Intervals[k].Child; to != 0; to = Intervals[to].Child)
                {
                    if (Intervals[to].First == 0)
                        continue;
                    int pos = Intervals[to].Start;
                    if (Intervals[from].First != 0 && Intervals[from].End == pos && Intervals[from].Loc != Intervals[to].Loc)
                    {
                        Block b = BlockOf(pos);
                        if (pos != b.From)
                        {
                            AddMove(Before, pos >> 2, Intervals[k].Value, Intervals[from].Loc, Intervals[to].Loc, 0);
                            if (Intervals[to].Loc >= FirstSlot)
                                _stores[k] += Weight(b);
                        }
                    }
                    from = to;
                }
            }
            foreach (Block b in Order)
            {
                if (!_flow.Normal(b))
                    continue;
                bool single = b.Succ.Length == 1;
                int[] where = single ? Edge : Start;
                foreach (int s in b.Succ)
                {
                    Block to = _f.Blocks[s];
                    int index = single ? Index[b.Last] : to.Order;
                    int row = to.Order * _words;
                    for (int w = 0; w < _words; w++)
                    {
                        for (ulong bits = _in[row + w]; bits != 0; bits &= bits - 1)
                        {
                            int value = _globalValue[w * 64 + BitOperations.TrailingZeroCount(bits)];
                            if (Intervals[Of[value]].Child == 0)
                                continue;
                            int x = At(value, b.To - 1), y = At(value, to.From);
                            if (x == y)
                                continue;
                            AddMove(where, index, value, x, y, 0);
                            if (y >= FirstSlot)
                                _stores[Of[value]] += Weight(single ? b : to);
                        }
                    }
                    for (int id = to.First; id != 0 && _f.Ins[id].Op == Op.Phi; id = _f.Ins[id].Next)
                    {
                        if (Of[id] == 0)
                            continue;
                        int p = to.Preds.IndexOf(b.Id);
                        int arg = _f.Phi(id)[p];
                        int y = At(id, to.From);
                        if (!HasValue(arg))
                        {
                            AddMove(where, index, id, None, y, arg);
                            continue;
                        }
                        int x = At(arg, b.To - 1);
                        if (x != y)
                            AddMove(where, index, id, x, y, 0);
                    }
                }
            }
            for (int k = 1; k < IntervalCount; k++)
            {
                if (Intervals[k].Parent != k || _stores[k] == 0)
                    continue;
                int value = Intervals[k].Value;
                ref Ins i = ref _f.Ins[value];
                Block home = _f.Blocks[i.Block];
                // Phi пишется в кадр на каждом входе, проще сохранить её там, где она уходит из регистра.
                if (i.Op == Op.Phi || Weight(home) > _stores[k])
                    continue;
                int def = i.Op is Op.Param or Op.CatchArg ? home.From : i.Op == Op.RetHi ? Index[i.A] * 4 + 2 : Index[value] * 4 + 2;
                int loc = At(value, def);
                if (loc >= FirstSlot)
                    continue;
                StoreAtDef[k] = true;
                StoreIndex[k] = def >> 2;
                int slot = _f.Ins[value].Ty == Ty.Void ? None : FindSlot(k);
                AddMove(After, def >> 2, value, loc, slot, 0);
            }
            // Сохранённому при определении больше ничего писать не надо.
            for (int n = 0; n < InsTotal; n++)
            {
                Prune(Before, n);
                Prune(Edge, n);
            }
            for (int n = 0; n < Order.Length; n++)
            {
                Prune(Start, n);
            }
        }

        /// <summary>Кусок получает значение перестановкой перед инструкцией, посреди которой он начался.</summary>
        public bool Copied(int k)
        {
            ref Interval i = ref Intervals[k];
            if ((i.Start & 3) == 0 || i.Parent == k)
                return false;
            int from = i.Parent;
            while (Intervals[from].Child != k)
                from = Intervals[from].Child;
            return Intervals[from].First != 0 && Intervals[from].End == i.Start;
        }

        public int HomeSlot(int parent) => FindSlot(parent);

        private int FindSlot(int parent)
        {
            for (int k = parent; k != 0; k = Intervals[k].Child)
            {
                if (Intervals[k].Loc >= FirstSlot)
                    return Intervals[k].Loc;
            }
            return None;
        }

        private void Prune(int[] where, int n)
        {
            ref int link = ref where[n];
            while (link != 0)
            {
                ref Move m = ref Moves[link];
                if (m.To >= FirstSlot && m.Leaf == 0 && Of[m.Value] != 0 && StoreAtDef[Of[m.Value]] && _f.Ins[m.Value].Op != Op.Phi)
                    link = m.Next;
                else
                    link = ref m.Next;
            }
        }

        public void ForGc(Action<int, int, int> visit)
        {
            for (int k = 1; k < IntervalCount; k++)
            {
                if (!_f.Ins[Intervals[k].Value].Ty.IsGc())
                    continue;
                for (int r = Intervals[k].First; r != 0; r = _ranges[r].Next)
                    visit(k, _ranges[r].Start, _ranges[r].End);
            }
        }

        public string Describe(int parent)
        {
            var s = new System.Text.StringBuilder();
            for (int k = parent; k != 0; k = Intervals[k].Child)
            {
                s.Append(Intervals[k].Loc).Append(':');
                for (int r = Intervals[k].First; r != 0; r = _ranges[r].Next)
                    s.Append($"[{_ranges[r].Start},{_ranges[r].End})");
                s.Append(" {");
                for (int u = Intervals[k].FirstUse; u != 0; u = _uses[u].Next)
                    s.Append($"{_uses[u].Pos}{(_uses[u].Rule == 0 ? "" : _uses[u].Rule == 1 ? "r" : "R")} ");
                s.Append("} ");
            }
            return s.ToString();
        }
    }
}
