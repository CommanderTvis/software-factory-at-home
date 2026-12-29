// Упрощение и нумерация значений по дереву доминаторов, известные факты о ветвлениях, удаление мёртвого кода.
using System;
using System.Collections.Generic;
using System.Numerics;

using ILCompiler.DependencyAnalysis;

using Internal.JitInterface;

namespace Sfah.Direct
{
    internal sealed class Optimizer(Func f, Flow flow)
    {
        private struct Entry
        {
            public int Head, A, B, C, Version;
            public long Imm;
            public object Sym;
            public int Value, Next, Bucket;
        }

        // Чтение, которое ещё верно в текущей точке блока.
        private struct Known
        {
            public int A, B, Value;
            public byte Scale;
            public Mem Mem;
            public Ty Ty;
            public long Imm;
        }

        private readonly Func _f = f;
        private readonly Flow _flow = flow;
        private int[] _subst = [];
        private readonly int[] _buckets = new int[2048];
        private Entry[] _entries = new Entry[1024];
        private int _count = 1;
        private readonly List<Known> _known = [];
        private int _heap, _local, _versions;
        private int[] _heapOut = [], _localOut = [];
        private byte[] _clobbers = [];
        private int _at;
        private bool _changedFlow;

        // Факты хранятся в той же таблице под несуществующими операциями.
        private const Op FactLow = Op.CheckOvf, FactValue = Op.Nop, FactNonNull = Op.NullCheck, FactBounds = Op.BoundsCheck;

        private int Resolve(int id)
        {
            while (id < _subst.Length && _subst[id] != 0)
                id = _subst[id];
            return id;
        }

        public bool Run()
        {
            if (_subst.Length <= _f.InsCount)
                _subst = new int[_f.InsCount * 2];
            else
                Array.Clear(_subst, 0, _f.InsCount);
            Array.Clear(_buckets);
            _count = 1;
            _versions = 0;
            _changedFlow = false;
            int n = _flow.RpoCount;
            if (_heapOut.Length < n)
            {
                _heapOut = new int[n * 2];
                _localOut = new int[n * 2];
                _clobbers = new byte[n * 2];
            }
            Array.Clear(_heapOut, 0, n);
            Array.Clear(_localOut, 0, n);
            Clobbers();
            Lengths();
            Walk();
            // Аргументы Phi с обратных рёбер стали известны только теперь.
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    ref Ins i = ref _f.Ins[id];
                    if (i.Op == Op.Phi)
                    {
                        foreach (ref int arg in _f.Phi(id))
                            arg = Resolve(arg);
                        continue;
                    }
                    int count = Operands.Count(i);
                    for (int k = 0; k < count; k++)
                    {
                        ref int op = ref Operands.At(ref i, k);
                        if (op != 0)
                            op = Resolve(op);
                    }
                }
            }
            bool changed = _changedFlow;
            if (changed)
                _flow.Refresh(_f);
            changed |= SamePhis();
            changed |= JoinLoads();
            RemoveDead();
            return changed;
        }

        // Phi, у которой все входы равны, — это сам вход. Снимаются и после удаления веток.
        private bool SamePhis()
        {
            bool any = false, again = true;
            while (again)
            {
                again = false;
                foreach (Block b in _flow.Live)
                {
                    for (int id = b.First; id != 0 && _f.Ins[id].Op == Op.Phi;)
                    {
                        int next = _f.Ins[id].Next;
                        int same = 0;
                        bool one = true;
                        foreach (ref int arg in _f.Phi(id))
                        {
                            arg = Resolve(arg);
                            if (arg == id || arg == same)
                                continue;
                            one &= same == 0;
                            same = arg;
                        }
                        if (one && same != 0)
                        {
                            _subst[id] = same;
                            _f.Remove(id);
                            again = any = true;
                        }
                        id = next;
                    }
                }
            }
            if (!any)
                return false;
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    ref Ins i = ref _f.Ins[id];
                    if (i.Op == Op.Phi)
                    {
                        foreach (ref int arg in _f.Phi(id))
                            arg = Resolve(arg);
                        continue;
                    }
                    int count = Operands.Count(i);
                    for (int k = 0; k < count; k++)
                    {
                        ref int op = ref Operands.At(ref i, k);
                        if (op != 0)
                            op = Resolve(op);
                    }
                }
            }
            return true;
        }

        // ---------- Обход ----------

        private void Walk()
        {
            ReadOnlySpan<Block> live = _flow.Live;
            var child = new int[live.Length];
            var sibling = new int[live.Length];
            Array.Fill(child, -1);
            Array.Fill(sibling, -1);
            int roots = -1;
            for (int n = live.Length - 1; n >= 0; n--)
            {
                if (live[n].IDom < 0)
                {
                    sibling[n] = roots;
                    roots = n;
                }
                else
                {
                    int d = _f.Blocks[live[n].IDom].Rpo;
                    sibling[n] = child[d];
                    child[d] = n;
                }
            }
            var walk = new List<(int Block, int Mark, int Child)>();
            for (int root = roots; root >= 0; root = sibling[root])
            {
                Visit(live[root]);
                walk.Add((root, 1, child[root]));
                while (walk.Count != 0)
                {
                    (int n, int mark, int c) = walk[^1];
                    if (c < 0)
                    {
                        Undo(mark);
                        walk.RemoveAt(walk.Count - 1);
                        continue;
                    }
                    walk[^1] = (n, mark, sibling[c]);
                    int start = _count;
                    Visit(live[c]);
                    walk.Add((c, start, child[c]));
                }
            }
        }

        private void Undo(int mark)
        {
            while (_count > mark)
            {
                ref Entry e = ref _entries[--_count];
                _buckets[e.Bucket] = e.Next;
                e.Sym = null;
            }
        }

        /// <summary>Какая память меняется внутри цикла. Верно до следующего изменения графа.</summary>
        internal void Prepare()
        {
            if (_clobbers.Length < _flow.RpoCount)
                _clobbers = new byte[_flow.RpoCount * 2];
            Clobbers();
        }

        internal byte Dirty(Block head) => _clobbers[head.Rpo];
        internal bool Private(int addr) => PrivateVar(addr) >= 0;

        // Циклы, внутри которых память не меняется.
        private void Clobbers()
        {
            Array.Clear(_clobbers, 0, _flow.RpoCount);
            foreach (Block b in _flow.Live)
            {
                byte what = 0;
                for (int id = b.First; id != 0 && what != 3; id = _f.Ins[id].Next)
                    what |= Effect(_f.Ins[id]);
                if (what == 0)
                    continue;
                Block head = b.IsLoopHead ? b : b.LoopHead >= 0 ? _f.Blocks[b.LoopHead] : null;
                while (head != null)
                {
                    _clobbers[head.Rpo] |= what;
                    head = head.LoopHead >= 0 ? _f.Blocks[head.LoopHead] : null;
                }
            }
        }

        /// <summary>1 — может измениться память, видная снаружи, 2 — память своих переменных.</summary>
        private byte Effect(in Ins i)
        {
            switch (i.Op)
            {
                case Op.StVar:
                    return _f.Vars[i.A].Exposed ? (byte)1 : (byte)2;
                case Op.Store: case Op.StoreRef: case Op.CopyBlk: case Op.ZeroBlk:
                    return PrivateVar(i.A) >= 0 ? (byte)2 : (byte)1;
                case Op.Load:
                    return i.Has(InsFlags.Volatile) ? (byte)1 : (byte)0;
                case Op.Call:
                    return ((CallInfo)i.Sym) is { Pure: true, Init: false } ? (byte)0 : (byte)1;
                case Op.Xchg: case Op.Xadd: case Op.CmpXchg: case Op.LockAnd: case Op.LockOr: case Op.LockXor: case Op.Fence: case Op.GcPoll: case Op.LocAlloc:
                    return 1;
                default:
                    return 0;
            }
        }

        // Переменная в кадре, адрес которой никому не отдан.
        private int PrivateVar(int addr)
        {
            ref Ins a = ref _f.Ins[addr];
            return a.Op == Op.LclAddr && !_f.Vars[a.A].Exposed ? a.A : -1;
        }

        private void Visit(Block b)
        {
            _known.Clear();
            _heap = Join(b, _heapOut, 1);
            _local = Join(b, _localOut, 2);
            BranchFacts(b);
            if (b.IsLoopHead)
                Counters(b);
            for (int id = b.First; id != 0;)
            {
                int next = _f.Ins[id].Next;
                _at = id;
                Step(id, b);
                id = next;
            }
            _heapOut[b.Rpo] = _heap;
            _localOut[b.Rpo] = _local;
        }

        private int Join(Block b, int[] versions, int what)
        {
            if (b.Preds.Count == 0 || Flow.IsRoot(b) || (b.IsLoopHead && (_clobbers[b.Rpo] & what) != 0))
                return ++_versions;
            int same = 0;
            foreach (int p in b.Preds)
            {
                int v = versions[_f.Blocks[p].Rpo];
                if (v == 0)
                {
                    // Ещё не пройденный вход: обратное ребро цикла без записей. Чужое ребро сюда ведёт из async-метода: он продолжается и посреди цикла.
                    if (b.IsLoopHead && _flow.InLoop(_f.Blocks[p], b))
                        continue;
                    return ++_versions;
                }
                if (same != 0 && same != v)
                    return ++_versions;
                same = v;
            }
            return same != 0 ? same : ++_versions;
        }

        private void BranchFacts(Block b)
        {
            if (b.Preds.Count != 1)
                return;
            Block p = _f.Blocks[b.Preds[0]];
            ref Ins br = ref _f.Ins[p.Last];
            if (br.Op != Op.Br || p.Succ[0] == p.Succ[1])
                return;
            Assume(Resolve(br.A), p.Succ[0] == b.Id);
        }

        private int _one, _zero;

        private void Assume(int cond, bool yes)
        {
            // Значения 1 и 0 здесь — особые метки, настоящая константа создаётся в месте использования.
            Put(FactValue, 0, 0, cond, 0, 0, 0, 0, null, yes ? -1 : -2);
            ref Ins c = ref _f.Ins[cond];
            if (c.Op != Op.Cmp)
                return;
            int a = Resolve(c.A), bb = Resolve(c.B);
            Cond op = c.Cond;
            Put(Op.Cmp, Ty.I32, (byte)op, a, bb, 0, 0, 0, null, yes ? -1 : -2);
            Put(Op.Cmp, Ty.I32, (byte)op.Negate(), a, bb, 0, 0, 0, null, yes ? -2 : -1);
            Bound(yes ? op : op.Negate(), a, bb);
            if (_f.Ins[bb].Op == Op.Const && _f.Ins[bb].Imm == 0 && (op == Cond.Ne && yes || op == Cond.Eq && !yes))
                Put(FactNonNull, 0, 0, a, 0, 0, 0, 0, null, -1);
        }

        // Из сравнения с неотрицательным числом следует нижняя граница.
        private void Bound(Cond op, int a, int b)
        {
            if (_f.Ins[a].Ty != Ty.I32)
                return;
            if (op is Cond.Lt or Cond.Le)
                Upper(a, b);
            else if (op is Cond.Gt or Cond.Ge)
                Upper(b, a);
            if (op is Cond.Gt or Cond.Ge && Low(b) is var low && (low >= 0 || op == Cond.Gt && IsConst(b, out long minus) && minus == -1))
                AtLeast(a, op == Cond.Gt ? low + 1 : low);
            else if (op is Cond.Lt or Cond.Le && Low(a) is >= 0 and var from)
                AtLeast(b, op == Cond.Lt ? from + 1 : from);
        }

        // Меньше «длина минус сколько-то» — значит, меньше и самой длины.
        private void Upper(int id, int limit)
        {
            (int whole, long less) = Split(limit);
            if (less < 0 && less > int.MinValue && Low(whole) >= 0)
                Put(Op.Cmp, Ty.I32, (byte)Cond.Lt, id, whole, 0, 0, 0, null, -1);
        }

        private void AtLeast(int id, long low)
        {
            if (low <= int.MaxValue && Low(id) < low && _f.Ins[id].Op != Op.Const)
                Put(FactLow, 0, 0, id, 0, 0, 0, 0, null, (int)Math.Min(low, int.MaxValue - 1) + 1);
        }

        /// <summary>Число не меньше этого. -1, если оно может быть и отрицательным.</summary>
        private long Low(int id)
        {
            ref Ins i = ref _f.Ins[id];
            if (i.Op == Op.Const)
                return i.Imm >= 0 ? i.Imm : -1;
            int known = Get(FactLow, 0, 0, id, 0, 0, 0, 0, null);
            if (known > 0)
                return known - 1;
            return Range(id) is >= 0 and <= int.MaxValue || IsLength(id) || id < _lengths.Length && _lengths[id] ? 0 : -1;
        }

        private bool[] _lengths = [];

        // Длина, с которой сверяют индекс, отрицательной не бывает: ни у массива, ни у строки, ни у Span.
        private void Lengths()
        {
            if (_lengths.Length < _f.InsCount)
                _lengths = new bool[_f.InsCount * 2];
            Array.Clear(_lengths);
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    if (_f.Ins[id].Op == Op.BoundsCheck)
                        _lengths[_f.Ins[id].B] = true;
                }
            }
        }

        // Длина массива или строки.
        private bool IsLength(int id)
        {
            ref Ins i = ref _f.Ins[id];
            return i.Op == Op.Load && i.Has(InsFlags.Invariant) && i.Mem == Mem.I32 && i.Imm == 8 && i.B == 0 && _f.Ins[i.A].Ty == Ty.Ref;
        }

        private bool Less(int a, int b) =>
            Get(Op.Cmp, Ty.I32, (byte)Cond.Lt, a, b, 0, 0, 0, null) == -1 || Get(Op.Cmp, Ty.I32, (byte)Cond.Gt, b, a, 0, 0, 0, null) == -1;

        // Число, прибавленное к значению: x + c.
        private (int Base, long Add) Split(int id)
        {
            ref Ins i = ref _f.Ins[id];
            return i.Op == Op.Add && i.Ty == Ty.I32 && IsConst(i.B, out long c) ? (i.A, c) : (id, 0);
        }

        /// <summary>Счётчики цикла: чем ограничены значения, с которыми в него входят и возвращаются.</summary>
        private void Counters(Block b)
        {
            for (int id = b.First; id != 0 && _f.Ins[id].Op == Op.Phi; id = _f.Ins[id].Next)
            {
                if (_f.Ins[id].Ty != Ty.I32)
                    continue;
                Span<int> args = _f.Phi(id);
                long step = 0, low = long.MaxValue;
                int init = 0, limit = 0;
                bool same = true, single = true;
                for (int k = 0; k < args.Length && step != long.MinValue; k++)
                {
                    int arg = Resolve(args[k]);
                    (int from, long add) = Split(arg);
                    if (Resolve(from) == id && add != 0)
                    {
                        // Шаги в одну сторону.
                        step = step != 0 && Math.Sign(step) != Math.Sign(add) ? long.MinValue : Math.Abs(add) > Math.Abs(step) ? add : step;
                    }
                    else if (_flow.InLoop(_f.Blocks[b.Preds[k]], b))
                    {
                        step = long.MinValue;
                    }
                    else
                    {
                        single &= init == 0 || init == arg;
                        init = arg;
                        low = Math.Min(low, Low(arg));
                    }
                    int top = Limit(b, k, arg);
                    same &= top != 0 && (limit == 0 || limit == top);
                    limit = top;
                }
                if (step == long.MinValue || step == 0 || low == long.MaxValue)
                    continue;
                if (step > 0)
                {
                    // Перед каждым шагом счётчик меньше границы. Длина массива не доходит до края чисел на 56, а с шагом 1 перейти край нельзя вовсе.
                    if (!same || !(step == 1 || step <= 56 && IsLength(limit)))
                        continue;
                    Put(Op.Cmp, Ty.I32, (byte)Cond.Lt, id, limit, 0, 0, 0, null, -1);
                    Upper(id, limit);
                    if (low < 0)
                        continue;
                    AtLeast(id, low);
                    Put(Op.Cmp, Ty.I32, (byte)Cond.LtU, id, limit, 0, 0, 0, null, -1);
                    Put(Op.Cmp, Ty.I32, (byte)Cond.GeU, id, limit, 0, 0, 0, null, -2);
                    continue;
                }
                // Вниз: счётчик не больше начального значения, если до каждого шага он был неотрицателен.
                if (!single || !Positive(b, id, args))
                    continue;
                AtLeast(id, 0);
                (int whole, long less) = Split(init);
                if (less < 0 && less > int.MinValue && Low(whole) >= 0)
                {
                    Put(Op.Cmp, Ty.I32, (byte)Cond.Lt, id, whole, 0, 0, 0, null, -1);
                    Put(Op.Cmp, Ty.I32, (byte)Cond.LtU, id, whole, 0, 0, 0, null, -1);
                }
            }
        }

        // Условие на ребре: ветвление в конце цепочки блоков, у которых один вход.
        private bool Edge(Block to, int from, out Cond op, out int a, out int b)
        {
            (op, a, b) = (default, 0, 0);
            Block p = _f.Blocks[from];
            for (int guard = 0; guard < 4; guard++)
            {
                ref Ins last = ref _f.Ins[p.Last];
                if (last.Op == Op.Br && p.Succ[0] != p.Succ[1])
                {
                    ref Ins c = ref _f.Ins[Resolve(last.A)];
                    if (c.Op != Op.Cmp)
                        return false;
                    op = p.Succ[0] == to.Id ? c.Cond : c.Cond.Negate();
                    (a, b) = (Resolve(c.A), Resolve(c.B));
                    return _f.Ins[a].Ty == Ty.I32;
                }
                if (last.Op != Op.Jump || p.Preds.Count != 1 || Flow.IsRoot(p))
                    return false;
                to = p;
                p = _f.Blocks[p.Preds[0]];
            }
            return false;
        }

        // Граница, меньше которой аргумент Phi на этом ребре. Она должна быть вычислена до цикла.
        private int Limit(Block b, int k, int arg)
        {
            if (!Edge(b, b.Preds[k], out Cond op, out int x, out int y))
                return 0;
            int limit = op == Cond.Lt && x == arg ? y : op == Cond.Gt && y == arg ? x : 0;
            // Сравнение константы с длиной записано наоборот или через «не ноль».
            if (limit == 0 && IsConst(arg, out long value) && value >= 0 && !IsConst(x, out _) && IsConst(y, out long than)
                && (op == Cond.Gt && than >= value || op == Cond.Ge && than > value || op is Cond.Ne or Cond.GtU && than == 0 && value == 0 && IsLength(x)))
                limit = x;
            return limit != 0 && !_flow.InLoop(_f.Blocks[_f.Ins[limit].Block], b) ? limit : 0;
        }

        private bool Positive(Block b, int id, Span<int> args)
        {
            for (int k = 0; k < args.Length; k++)
            {
                int arg = Resolve(args[k]);
                if (Low(arg) >= 0 && !_flow.InLoop(_f.Blocks[b.Preds[k]], b))
                    continue;
                if (!Edge(b, b.Preds[k], out Cond op, out int x, out int y) || x != arg || !IsConst(y, out long than) || !(op == Cond.Ge && than >= 0 || op == Cond.Gt && than >= -1))
                    return false;
            }
            return true;
        }

        // ---------- Чтения на слияниях ----------

        /// <summary>
        /// Чтение в начале блока, которое на каждом входе уже было сделано, берёт готовое значение через Phi.
        /// Так устроен любой перевёрнутый цикл: проверка перед ним, проверка внизу и чтение того же поля в теле.
        /// </summary>
        private bool JoinLoads()
        {
            bool any = false;
            Span<int> found = stackalloc int[8];
            foreach (Block b in _flow.Live)
            {
                if (b.Preds.Count is < 2 or > 8 || Flow.IsRoot(b) || b.Cold)
                    continue;
                int steps = 0;
                for (int id = b.First; id != 0 && ++steps < 24;)
                {
                    int next = _f.Ins[id].Next;
                    ref Ins l = ref _f.Ins[id];
                    if (Dirties(l))
                        break;
                    if (l.Op != Op.Load || l.Has(InsFlags.Volatile) || !Before(l.A, b) || !Before(l.B, b))
                    {
                        id = next;
                        continue;
                    }
                    int count = 0;
                    foreach (int p in b.Preds)
                    {
                        int value = Available(_f.Blocks[p], id);
                        if (value == 0)
                            break;
                        found[count++] = value;
                    }
                    if (count == b.Preds.Count)
                    {
                        int phi = _f.NewPhi(b, l.Ty, count);
                        found[..count].CopyTo(_f.Phi(phi));
                        l = ref _f.Ins[id];
                        (l.Op, l.A, l.B, l.C, l.Imm, l.Sub, l.Scale, l.Flags) = (Op.Mov, phi, 0, 0, 0, 0, 0, 0);
                        any = true;
                    }
                    id = next;
                }
            }
            return any;
        }

        private bool Before(int id, Block b) => id == 0 || _f.Ins[id].Block != b.Id || _f.Ins[id].Op is Op.SymAddr or Op.LclAddr;

        private static bool Dirties(in Ins i) =>
            Operands.HasEffect(i) && !Operands.IsTerminator(i.Op) && i.Op is not (Op.Load or Op.NullCheck or Op.BoundsCheck or Op.CheckOvf or Op.CheckDivZero or Op.Div or Op.DivU or Op.Rem or Op.RemU
                or Op.AddOvf or Op.SubOvf or Op.MulOvf or Op.AddOvfU or Op.SubOvfU or Op.MulOvfU or Op.KeepAlive) || i.Op == Op.Load && i.Has(InsFlags.Volatile) || i.Op == Op.TlsAddr;

        // Значение, которое чтение дало бы в конце блока p. 0 — его нет или память с тех пор могла измениться.
        private int Available(Block p, int load)
        {
            ref Ins l = ref _f.Ins[load];
            int steps = 0;
            for (int hops = 0; hops < 4; hops++)
            {
                for (int id = p.Last; id != 0; id = _f.Ins[id].Prev)
                {
                    ref Ins i = ref _f.Ins[id];
                    if (++steps > 40)
                        return 0;
                    if (i.Op is Op.Load or Op.Store or Op.StoreRef && SameValue(i.A, l.A) && i.B == l.B && i.Scale == l.Scale)
                    {
                        if (i.Imm == l.Imm && i.Sub == l.Sub && !i.Has(InsFlags.Volatile))
                        {
                            if (i.Op == Op.Load && i.Ty == l.Ty)
                                return id;
                            if (i.Op != Op.Load)
                                return l.Mem is Mem.I32 or Mem.I64 or Mem.Ref or Mem.F32 or Mem.F64 && _f.Ins[i.C].Ty == l.Ty ? i.C : 0;
                        }
                        // Соседнее поле того же объекта чтению не мешает.
                        if (i.Imm + i.Mem.Size() <= l.Imm || l.Imm + l.Mem.Size() <= i.Imm)
                            continue;
                    }
                    if (Dirties(i))
                        return 0;
                }
                if (p.Preds.Count != 1 || Flow.IsRoot(p))
                    return 0;
                p = _f.Blocks[p.Preds[0]];
            }
            return 0;
        }

        private bool SameValue(int a, int b)
        {
            if (a == b)
                return true;
            ref Ins x = ref _f.Ins[a];
            ref Ins y = ref _f.Ins[b];
            return x.Op == y.Op && x.Op is Op.SymAddr or Op.LclAddr && y.Op == x.Op && x.Imm == y.Imm && x.A == y.A && Equals(x.Sym, y.Sym);
        }

        // ---------- Таблица ----------

        private static int Pack(Op op, Ty ty, byte sub, byte scale) => (int)op | (int)ty << 8 | sub << 16 | scale << 24;

        private int Bucket(int head, int a, int b, int c, int version, long imm, object sym)
        {
            ulong h = (uint)head * 0x9E3779B97F4A7C15UL;
            h = (h ^ (uint)a) * 0xC2B2AE3D27D4EB4FUL;
            h = (h ^ (uint)b) * 0x9E3779B97F4A7C15UL;
            h = (h ^ (uint)c ^ (ulong)(uint)version << 32) * 0xC2B2AE3D27D4EB4FUL;
            h = (h ^ (ulong)imm) * 0x9E3779B97F4A7C15UL;
            if (sym != null)
                h ^= (uint)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(sym) * 0xD6E8FEB86659FD93UL;
            return (int)(h >> 53);
        }

        private void Put(Op op, Ty ty, byte sub, int a, int b, int c, long imm, int version, object sym, int value, byte scale = 0)
        {
            if (_count == _entries.Length)
                Array.Resize(ref _entries, _count * 2);
            int head = Pack(op, ty, sub, scale);
            int bucket = Bucket(head, a, b, c, version, imm, sym);
            _entries[_count] = new Entry { Head = head, A = a, B = b, C = c, Version = version, Imm = imm, Sym = sym, Value = value, Next = _buckets[bucket], Bucket = bucket };
            _buckets[bucket] = _count++;
        }

        private int Get(Op op, Ty ty, byte sub, int a, int b, int c, long imm, int version, object sym, byte scale = 0)
        {
            int head = Pack(op, ty, sub, scale);
            for (int e = _buckets[Bucket(head, a, b, c, version, imm, sym)]; e != 0; e = _entries[e].Next)
            {
                ref Entry x = ref _entries[e];
                if (x.Head == head && x.A == a && x.B == b && x.C == c && x.Imm == imm && x.Version == version && ReferenceEquals(x.Sym, sym))
                    return x.Value;
            }
            return 0;
        }

        // ---------- Одна инструкция ----------

        private int New(Op op, Ty ty, int a = 0, int b = 0, long imm = 0, byte sub = 0, byte scale = 0)
        {
            int id = _f.NewIns(op, ty);
            ref Ins i = ref _f.Ins[id];
            (i.A, i.B, i.Imm, i.Sub, i.Scale) = (a, b, imm, sub, scale);
            _f.InsertBefore(_at, id);
            if (_subst.Length <= id)
                Array.Resize(ref _subst, id * 2);
            _subst[id] = 0;
            return Number(id);
        }

        private int Const(long value, Ty ty) => New(Op.Const, ty, imm: ty == Ty.I32 ? (int)value : value);
        private bool IsConst(int id, out long value)
        {
            value = _f.Ins[id].Imm;
            return _f.Ins[id].Op == Op.Const;
        }

        private void Replace(int id, int by)
        {
            if (id == by)
                return;
            if (_f.Ins[id].Has(InsFlags.NonNull) && !IsNonNull(by))
                Put(FactNonNull, 0, 0, by, 0, 0, 0, 0, null, -1);
            _subst[id] = by;
            _f.Remove(id);
        }

        /// <summary>Находит равное значение или запоминает это.</summary>
        private int Number(int id)
        {
            ref Ins i = ref _f.Ins[id];
            // Адрес объекта числом верен, пока объект закреплён. Второй fixed по тому же объекту берёт его заново: между ними объект мог переехать.
            if (i.Op == Op.Mov && i.Ty == Ty.I64 && _f.Ins[i.A].Ty.IsGc() && _f.Ins[i.A].Op is not (Op.SymAddr or Op.LclAddr))
                return id;
            int same = Get(i.Op, i.Ty, i.Sub, i.A, i.B, i.C, i.Imm, 0, i.Sym, i.Scale);
            if (same < 0)
            {
                int known = Const(same == -1 ? 1 : 0, Ty.I32);
                _f.Remove(id);
                return known;
            }
            if (same != 0)
            {
                if (same != id)
                {
                    _f.Ins[same].Flags |= i.Flags & InsFlags.NonNull;
                    _f.Remove(id);
                }
                return same;
            }
            Put(i.Op, i.Ty, i.Sub, i.A, i.B, i.C, i.Imm, 0, i.Sym, id, i.Scale);
            return id;
        }

        private void Step(int id, Block b)
        {
            ref Ins i = ref _f.Ins[id];
            if (i.Op == Op.Phi)
            {
                int same = 0;
                bool one = true;
                foreach (ref int arg in _f.Phi(id))
                {
                    arg = Resolve(arg);
                    if (arg == id || arg == same)
                        continue;
                    one &= same == 0;
                    same = arg;
                }
                if (one && same != 0)
                    Replace(id, same);
                return;
            }
            int count = Operands.Count(i);
            for (int k = 0; k < count; k++)
            {
                ref int op = ref Operands.At(ref i, k);
                if (op != 0)
                    op = Resolve(op);
            }
            switch (i.Op)
            {
                case Op.Load: Load(id); return;
                case Op.Store: case Op.StoreRef: Store(id); return;
                case Op.CopyBlk:
                    Address(id);
                    Clobber(_f.Ins[id].A, 0, _f.Ins[id].Imm);
                    return;
                case Op.ZeroBlk:
                    Clobber(i.A, 0, i.Imm);
                    return;
                case Op.NullCheck:
                    if (IsNonNull(i.A))
                        _f.Remove(id);
                    else
                        Put(FactNonNull, 0, 0, i.A, 0, 0, 0, 0, null, -1);
                    return;
                case Op.BoundsCheck: Bounds(id); return;
                case Op.CheckOvf:
                    if (IsConst(Condition(i.A), out long ovf) && ovf == 0)
                        _f.Remove(id);
                    return;
                case Op.Call: Call(id); return;
                case Op.Xchg: case Op.Xadd: case Op.CmpXchg: case Op.LockAnd: case Op.LockOr: case Op.LockXor: case Op.Fence: case Op.GcPoll: case Op.LocAlloc:
                    ClobberAll();
                    return;
                case Op.Br:
                {
                    int cond = Condition(i.A);
                    ref Ins br = ref _f.Ins[id];
                    if (IsConst(cond, out long taken))
                    {
                        b.Succ = [b.Succ[taken != 0 ? 0 : 1]];
                        br.Op = Op.Jump;
                        br.A = 0;
                        _changedFlow = true;
                        return;
                    }
                    // Проверка «не равно нулю» самой по себе ничего не добавляет.
                    ref Ins c = ref _f.Ins[cond];
                    if (c.Op == Op.Cmp && c.Cond is Cond.Eq or Cond.Ne && IsConst(c.B, out long zero) && zero == 0 && _f.Ins[c.A].Op == Op.Cmp)
                    {
                        br.A = c.A;
                        if (c.Cond == Cond.Eq)
                            b.Succ = [b.Succ[1], b.Succ[0]];
                        return;
                    }
                    br.A = cond;
                    return;
                }
                case Op.Switch:
                    if (IsConst(i.A, out long which))
                    {
                        b.Succ = [b.Succ[(uint)which < b.Succ.Length - 1 ? (int)which : b.Succ.Length - 1]];
                        i.Op = Op.Jump;
                        i.A = 0;
                        _changedFlow = true;
                    }
                    return;
                case Op.StVar:
                    ClobberVar(i.A);
                    return;
                case Op.Param: case Op.CatchArg: case Op.KeepAlive: case Op.Pause: case Op.RetHi: case Op.LdVar: case Op.FramePtr: case Op.RetAddr: case Op.Nop:
                    return;
            }
            if (Operands.IsTerminator(i.Op))
                return;
            int to = Simplify(id);
            if (to != id)
            {
                Replace(id, to);
                return;
            }
            // Операции с проверкой переполнения тоже объединяются: повтор бросил бы то же, но раньше.
            Replace2(id, Number(id));
        }

        private void Replace2(int id, int by)
        {
            if (by != id)
                _subst[id] = by;
        }

        private int Condition(int cond)
        {
            int known = Get(FactValue, 0, 0, cond, 0, 0, 0, 0, null);
            return known == 0 ? cond : Const(known == -1 ? 1 : 0, Ty.I32);
        }

        internal bool IsNonNull(int id)
        {
            ref Ins i = ref _f.Ins[id];
            if (i.Has(InsFlags.NonNull) || i.Op is Op.LclAddr or Op.SymAddr or Op.LocAlloc)
                return true;
            if (i.Op == Op.Mov && i.A != 0 && _f.Ins[i.A].Ty.Is64())
                return IsNonNull(i.A);
            if (i.Op is Op.Add or Op.Lea && i.Ty == Ty.ByRef && _f.Ins[i.A].Ty == Ty.Ref && i.Op is Op.Add or Op.Lea && IsNonNull(i.A))
                return true;
            return Get(FactNonNull, 0, 0, id, 0, 0, 0, 0, null) != 0;
        }

        // ---------- Память ----------

        /// <summary>Вносит в адрес сложения с константой, масштаб и второе слагаемое.</summary>
        private void Address(int id)
        {
            for (int guard = 0; guard < 8; guard++)
            {
                ref Ins i = ref _f.Ins[id];
                bool plain = i.Op is Op.Load or Op.Store or Op.StoreRef or Op.Lea;
                if (!plain)
                    return;
                ref Ins a = ref _f.Ins[i.A];
                if (a.Op == Op.Mov && _f.Ins[a.A].Ty.Is64() && i.Op != Op.Lea)
                {
                    // Барьер выбирался по старому типу адреса и уже записан во флаге.
                    i.A = a.A;
                    continue;
                }
                if (a.Op == Op.Add && a.Ty != Ty.I32)
                {
                    if (IsConst(a.B, out long c) && Small(i.Imm + c))
                    {
                        i.Imm += c;
                        i.A = a.A;
                        continue;
                    }
                    if (i.B == 0 && _f.Ins[a.B].Op != Op.Const && _f.Ins[a.B].Ty == Ty.I64)
                    {
                        i.B = a.B;
                        i.Scale = 1;
                        i.A = a.A;
                        continue;
                    }
                }
                else if (a.Op == Op.Lea && a.Ty != Ty.I32 && (i.B == 0 || a.B == 0) && Small(i.Imm + a.Imm))
                {
                    i.Imm += a.Imm;
                    if (a.B != 0)
                    {
                        i.B = a.B;
                        i.Scale = a.Scale;
                    }
                    i.A = a.A;
                    continue;
                }
                else if (a.Op == Op.LclAddr && a.Imm != 0 && Small(i.Imm + a.Imm))
                {
                    // Смещение внутри переменной живёт в самой инструкции: так видно, что адреса не пересекаются.
                    long offset = i.Imm + a.Imm;
                    int var = a.A;
                    int root = New(Op.LclAddr, a.Ty, var);
                    i = ref _f.Ins[id];
                    i.A = root;
                    i.Imm = offset;
                    continue;
                }
                if (i.B != 0)
                {
                    ref Ins x = ref _f.Ins[i.B];
                    if (x.Op == Op.Const && Small(i.Imm + x.Imm * i.Scale))
                    {
                        i.Imm += x.Imm * i.Scale;
                        i.B = 0;
                        i.Scale = 0;
                        continue;
                    }
                    if (x.Op == Op.Shl && IsConst(x.B, out long shift) && shift < 4 && i.Scale << (int)shift <= 8)
                    {
                        i.Scale <<= (int)shift;
                        i.B = x.A;
                        continue;
                    }
                    if (x.Op == Op.Mul && IsConst(x.B, out long mul) && mul is 2 or 4 or 8 && x.Op == Op.Mul && i.Scale * mul <= 8)
                    {
                        i.Scale = (byte)(i.Scale * mul);
                        i.B = x.A;
                        continue;
                    }
                    if (x.Op == Op.Add && x.Ty == Ty.I64 && IsConst(x.B, out long add) && Small(i.Imm + add * i.Scale))
                    {
                        i.Imm += add * i.Scale;
                        i.B = x.A;
                        continue;
                    }
                }
                return;
            }
        }

        private static bool Small(long value) => value is > -0x40000000 and < 0x40000000;

        private void Load(int id)
        {
            Address(id);
            ref Ins i = ref _f.Ins[id];
            if (i.Has(InsFlags.Volatile))
            {
                ClobberAll();
                return;
            }
            if (Folded(id, out int constant))
            {
                Replace(id, constant);
                return;
            }
            int version = Version(i);
            int same = Get(Op.Load, i.Ty, i.Sub, i.A, i.B, 0, i.Imm, version, null, i.Scale);
            if (same != 0)
            {
                Replace(id, same);
                return;
            }
            Faults(ref i);
            Put(Op.Load, i.Ty, i.Sub, i.A, i.B, 0, i.Imm, version, null, id, i.Scale);
            if (version != 0)
                Remember(new Known { A = i.A, B = i.B, Scale = i.Scale, Imm = i.Imm, Mem = i.Mem, Ty = i.Ty, Value = id });
        }

        // Каждая запись перебирает весь список, поэтому он короткий.
        private void Remember(in Known n)
        {
            if (_known.Count == 32)
                _known.RemoveAt(0);
            _known.Add(n);
        }

        private int Version(in Ins i) => i.Has(InsFlags.Invariant) ? 0 : PrivateVar(i.A) >= 0 ? _local : _heap;

        // Обращение по ссылке доказывает, что дальше она не null; повторное уже не может упасть.
        private void Faults(ref Ins i)
        {
            if (i.Has(InsFlags.NonFaulting) || i.B != 0 && _f.Ins[i.A].Ty != Ty.Ref)
                return;
            if (IsNonNull(i.A))
            {
                if (_f.Ins[i.A].Ty is Ty.Ref or Ty.ByRef && i.Imm is >= 0 and < 1 << 20 && i.B == 0)
                    i.Flags |= InsFlags.NonFaulting;
            }
            else if (i.Imm is >= 0 and < 4096 && i.B == 0)
            {
                Put(FactNonNull, 0, 0, i.A, 0, 0, 0, 0, null, -1);
            }
        }

        // Длина только что созданного массива.
        // Длина и символы строки из самой программы известны заранее.
        private bool Literal(string text, in Ins i, out long value)
        {
            value = 0;
            long offset = i.Imm;
            if (i.B != 0)
            {
                if (!IsConst(i.B, out long index))
                    return false;
                offset += index * i.Scale;
            }
            if (offset == 8 && i.Mem == Mem.I32)
            {
                value = text.Length;
                return true;
            }
            int size = i.Mem.Size();
            // За последним символом лежит ещё один нулевой.
            if (i.Mem is not (Mem.U8 or Mem.U16 or Mem.I32 or Mem.I64) || offset < 12 || offset + size > 12 + 2 * (text.Length + 1L))
                return false;
            for (int k = size - 1; k >= 0; k--)
            {
                int at = (int)(offset - 12) + k;
                char c = at / 2 < text.Length ? text[at / 2] : '\0';
                value = value << 8 | (byte)((at & 1) == 0 ? c : c >> 8);
            }
            if (size == 4)
                value = (int)value;
            return true;
        }

        private bool Folded(int id, out int value)
        {
            value = 0;
            ref Ins i = ref _f.Ins[id];
            if (_f.Ins[i.A] is { Op: Op.SymAddr, Imm: 0, Sym: ILCompiler.DependencyAnalysis.FrozenStringNode { Data: var text } } && Literal(text, i, out long part))
            {
                value = Const(part, i.Ty);
                return true;
            }
            if (!i.Has(InsFlags.Invariant) || i.Mem != Mem.I32 || i.Imm != 8 || i.B != 0 || _f.Ins[i.A] is not { Op: Op.Call, Sym: CallInfo { NewArray: true } make })
                return false;
            int length = make.Args[1].Val;
            while (_f.Ins[length].Op is Op.Sext32 or Op.Zext32)
                length = _f.Ins[length].A;
            if (IsConst(length, out long count))
                value = Const(count, Ty.I32);
            else if (_f.Ins[length].Ty == Ty.I32)
                value = length;
            return value != 0;
        }

        private void Store(int id)
        {
            Address(id);
            ref Ins i = ref _f.Ins[id];
            if (i.Op == Op.StoreRef && _f.Ins[i.A].Op == Op.LclAddr)
                i.Op = Op.Store;
            if (i.Op == Op.StoreRef && _f.Ins[i.C].Op == Op.Const)
                i.Op = Op.Store;
            Faults(ref i);
            if (i.Has(InsFlags.Volatile))
            {
                ClobberAll();
                return;
            }
            int value = i.C;
            Mem mem = i.Mem;
            Clobber(i.A, i.B != 0 ? long.MinValue : i.Imm, mem.Size());
            i = ref _f.Ins[id];
            // Прочитать сразу после записи — значит взять то же значение.
            if (mem.Size() >= 4 && _f.Ins[value].Ty == mem.ToTy())
            {
                int version = Version(i);
                if (version != 0)
                {
                    Put(Op.Load, mem.ToTy(), (byte)mem, i.A, i.B, 0, i.Imm, version, null, value, i.Scale);
                    Remember(new Known { A = i.A, B = i.B, Scale = i.Scale, Imm = i.Imm, Mem = mem, Ty = mem.ToTy(), Value = value });
                }
            }
        }

        private void Clobber(int addr, long offset, long size)
        {
            int own = PrivateVar(addr);
            ref Ins target = ref _f.Ins[addr];
            bool frame = target.Op == Op.LclAddr;
            if (own >= 0)
                _local = ++_versions;
            else
                _heap = ++_versions;
            if (frame && offset != long.MinValue)
                offset += target.Imm;
            // Чтения, которых эта запись точно не касается, остаются верными.
            for (int k = _known.Count - 1; k >= 0; k--)
            {
                Known n = _known[k];
                int var = PrivateVar(n.A);
                if ((var >= 0) != (own >= 0))
                    continue;
                ref Ins from = ref _f.Ins[n.A];
                bool apart = false;
                if (frame && from.Op == Op.LclAddr)
                {
                    long at = n.Imm + from.Imm;
                    apart = from.A != target.A || (n.B == 0 && offset != long.MinValue && (at + n.Mem.Size() <= offset || at >= offset + size));
                }
                else if (n.A == addr)
                {
                    apart = n.B == 0 && offset != long.MinValue && (n.Imm + n.Mem.Size() <= offset || n.Imm >= offset + size);
                }
                if (apart)
                    Put(Op.Load, n.Ty, (byte)n.Mem, n.A, n.B, 0, n.Imm, own >= 0 ? _local : _heap, null, n.Value, n.Scale);
                else
                    _known.RemoveAt(k);
            }
        }

        // Запись в переменную по имени меняет и то, что читается через её адрес.
        private void ClobberVar(int var)
        {
            bool exposed = _f.Vars[var].Exposed;
            int version = ++_versions;
            (exposed ? ref _heap : ref _local) = version;
            for (int k = _known.Count - 1; k >= 0; k--)
            {
                Known n = _known[k];
                if (PrivateVar(n.A) < 0 != exposed)
                    continue;
                ref Ins from = ref _f.Ins[n.A];
                if (from.Op == Op.LclAddr && from.A != var)
                    Put(Op.Load, n.Ty, (byte)n.Mem, n.A, n.B, 0, n.Imm, version, null, n.Value, n.Scale);
                else
                    _known.RemoveAt(k);
            }
        }

        private void ClobberAll()
        {
            _heap = ++_versions;
            for (int k = _known.Count - 1; k >= 0; k--)
            {
                if (PrivateVar(_known[k].A) < 0)
                    _known.RemoveAt(k);
            }
        }

        private void Call(int id)
        {
            var call = (CallInfo)_f.Ins[id].Sym;
            if (call.Pure && call.ArgCount <= 2 && call.Kind == CallKind.Direct)
            {
                int arg = call.ArgCount > 0 ? call.Args[0].Val : 0, second = call.ArgCount > 1 ? call.Args[1].Val : 0;
                int same = Get(Op.Call, call.Ret, 0, arg, second, 0, 0, 0, call.Target);
                if (same != 0)
                    Replace(id, same);
                else
                {
                    // Конструктор класса может поменять любой статик, прочитанный раньше.
                    if (call.Init)
                        ClobberAll();
                    Put(Op.Call, call.Ret, 0, arg, second, 0, 0, 0, call.Target, id);
                }
                return;
            }
            if (!call.Pure || call.Init)
                ClobberAll();
        }

        // ---------- Границы ----------

        private void Bounds(int id)
        {
            ref Ins i = ref _f.Ins[id];
            int index = i.A, length = i.B;
            if (IsConst(index, out long at))
            {
                if (IsConst(length, out long count) && (ulong)at < (ulong)count)
                {
                    _f.Remove(id);
                    return;
                }
                if (Get(FactBounds, 0, 0, 0, length, 0, at, 0, null) != 0)
                {
                    _f.Remove(id);
                    return;
                }
                for (long k = at; k >= 0 && k > at - 16; k--)
                    Put(FactBounds, 0, 0, 0, length, 0, k, 0, null, -1);
                return;
            }
            // Индекс уже ограничен маской или остатком.
            if (IsConst(length, out long limit))
            {
                ref Ins x = ref _f.Ins[index];
                if (x.Op == Op.And && IsConst(x.B, out long mask) && mask >= 0 && mask < limit)
                {
                    _f.Remove(id);
                    return;
                }
                if (Range(index) is var top and >= 0 && top < limit)
                {
                    _f.Remove(id);
                    return;
                }
            }
            if (Get(FactBounds, 0, 0, index, length, 0, 0, 0, null) != 0 || Get(Op.Cmp, Ty.I32, (byte)Cond.LtU, index, length, 0, 0, 0, null) == -1)
            {
                _f.Remove(id);
                return;
            }
            if (Within(index, length))
            {
                _f.Remove(id);
                return;
            }
            if (IsLength(length))
                AtLeast(index, 0);
            Put(FactBounds, 0, 0, index, length, 0, 0, 0, null, -1);
            // После удачной проверки известно и само сравнение.
            Put(Op.Cmp, Ty.I32, (byte)Cond.LtU, index, length, 0, 0, 0, null, -1);
            Put(Op.Cmp, Ty.I32, (byte)Cond.GeU, index, length, 0, 0, 0, null, -2);
        }

        // Индекс из двух проверенных границ, в том числе на шаг в сторону от счётчика.
        private bool Within(int index, int length)
        {
            if (Low(index) >= 0 && Less(index, length))
                return true;
            (int from, long add) = Split(index);
            if (add == 0 || Low(length) < 0)
                return false;
            long low = Low(from);
            if (add < 0)
                return low >= -add && (Less(from, length) || Get(Op.Cmp, Ty.I32, (byte)Cond.LtU, from, length, 0, 0, 0, null) == -1);
            if (low < 0)
                return false;
            // from < length - add: разность не переполнится, оба числа неотрицательны.
            int less = Get(Op.Add, Ty.I32, 0, length, ConstOf(-add), 0, 0, 0, null);
            return less > 0 && Less(from, less);
        }

        // Уже созданная константа с таким значением; 0 — её нет.
        private int ConstOf(long value) => Get(Op.Const, Ty.I32, 0, 0, 0, 0, value, 0, null);

        /// <summary>Наибольшее значение, если известно, что число неотрицательно и невелико. Иначе -1.</summary>
        private long Range(int id)
        {
            ref Ins i = ref _f.Ins[id];
            switch (i.Op)
            {
                case Op.Const: return i.Imm >= 0 ? i.Imm : -1;
                case Op.Zext8: return 255;
                case Op.Zext16: return 65535;
                case Op.Load: return i.Mem == Mem.U8 ? 255 : i.Mem == Mem.U16 ? 65535 : -1;
                case Op.Cmp: return 1;
                case Op.And:
                    if (IsConst(i.B, out long mask) && mask >= 0)
                        return mask;
                    return -1;
                case Op.Shr:
                    if (IsConst(i.B, out long shift) && shift > 0)
                        return i.Ty == Ty.I32 ? uint.MaxValue >> (int)shift : (long)(ulong.MaxValue >> (int)shift);
                    return -1;
                case Op.Popcnt: case Op.Lzcnt: case Op.Tzcnt: return 64;
                case Op.Bsr: case Op.Bsf: return 63;
                case Op.Zext32: case Op.Trunc:
                {
                    long inner = Range(i.A);
                    return inner is >= 0 and <= int.MaxValue ? inner : -1;
                }
                case Op.RemU:
                    return IsConst(i.B, out long mod) && mod > 0 ? mod - 1 : -1;
                default: return -1;
            }
        }

        // ---------- Упрощение ----------

        private bool Reinterpret(int id) => _f.Ins[id].Op == Op.Hw && (HwForm)_f.Ins[id].Sub == HwForm.Cast;

        private int Simplify(int id)
        {
            ref Ins i = ref _f.Ins[id];
            int a = i.A, b = i.B;
            Ty ty = i.Ty;
            bool ca = IsConst(a, out long va) && a != 0, cb = IsConst(b, out long vb) && b != 0;
            switch (i.Op)
            {
                case Op.Mov:
                    if (_f.Ins[a].Ty == ty)
                        return a;
                    if (ca)
                        return Const(va, ty);
                    if (_f.Ins[a].Op == Op.Mov && _f.Ins[_f.Ins[a].A].Ty == ty && !_f.Ins[_f.Ins[a].A].Ty.IsGc())
                        return _f.Ins[a].A;
                    return id;
                case Op.Add: case Op.Sub: case Op.Mul: case Op.And: case Op.Or: case Op.Xor: case Op.Shl: case Op.Shr: case Op.Sar: case Op.Rol: case Op.Ror:
                case Op.Div: case Op.DivU: case Op.Rem: case Op.RemU:
                    return Arithmetic(id);
                case Op.Neg:
                    if (ca)
                        return Const(-va, ty);
                    return _f.Ins[a].Op == Op.Neg ? _f.Ins[a].A : id;
                case Op.Not:
                    if (ca)
                        return Const(~va, ty);
                    return _f.Ins[a].Op == Op.Not ? _f.Ins[a].A : id;
                case Op.Cmp:
                    return Compare(id);
                case Op.Sext32:
                    if (ca)
                        return Const((int)va, Ty.I64);
                    // Неотрицательное расширяется нулями: это чаще всего ничего не стоит.
                    if (Range(a) is >= 0 and <= int.MaxValue)
                        return New(Op.Zext32, Ty.I64, a);
                    return id;
                case Op.Zext32:
                    if (ca)
                        return Const((uint)va, Ty.I64);
                    return id;
                case Op.Trunc:
                {
                    if (ca)
                        return Const((int)va, Ty.I32);
                    ref Ins x = ref _f.Ins[a];
                    if (x.Op is Op.Sext32 or Op.Zext32)
                        return x.A;
                    return id;
                }
                case Op.Zext8: return Extend(id, a, ca, (byte)va, 255);
                case Op.Zext16: return Extend(id, a, ca, (ushort)va, 65535);
                case Op.Sext8:
                    if (ca)
                        return Const((sbyte)va, Ty.I32);
                    return _f.Ins[a].Op == Op.Sext8 || (_f.Ins[a].Op == Op.Load && _f.Ins[a].Mem == Mem.I8) || Range(a) is >= 0 and <= 127 ? a : id;
                case Op.Sext16:
                    if (ca)
                        return Const((short)va, Ty.I32);
                    return _f.Ins[a].Op is Op.Sext16 or Op.Sext8 || (_f.Ins[a].Op == Op.Load && _f.Ins[a].Mem is Mem.I16 or Mem.I8 or Mem.U8 && _f.Ins[a].Op == Op.Load) || Range(a) is >= 0 and <= 32767 ? a : id;
                case Op.Lea:
                {
                    Address(id);
                    i = ref _f.Ins[id];
                    if (i.B == 0)
                    {
                        if (i.Imm == 0)
                            return _f.Ins[i.A].Ty == ty ? i.A : New(Op.Mov, ty, i.A);
                        long imm = i.Imm;
                        int from = i.A;
                        InsFlags keep = i.Flags & InsFlags.NonNull;
                        int sum = New(Op.Add, ty, from, Const(imm, ty == Ty.I32 ? Ty.I32 : Ty.I64));
                        _f.Ins[sum].Flags |= keep;
                        return sum;
                    }
                    return id;
                }
                case Op.Select:
                {
                    int cond = Condition(a);
                    if (IsConst(cond, out long pick))
                        return pick != 0 ? b : _f.Ins[id].C;
                    int other = _f.Ins[id].C;
                    if (b == other)
                        return b;
                    if (ty == Ty.I32 && cb && vb is 0 or 1 && IsConst(other, out long last) && last == 1 - vb && _f.Ins[cond].Op == Op.Cmp)
                    {
                        if (vb == 1)
                            return cond;
                        ref Ins c = ref _f.Ins[cond];
                        return New(Op.Cmp, Ty.I32, c.A, c.B, sub: (byte)c.Cond.Negate());
                    }
                    return id;
                }
                case Op.AddOvf: case Op.SubOvf: case Op.MulOvf: case Op.AddOvfU: case Op.SubOvfU: case Op.MulOvfU:
                    return Checked(id, ca, va, cb, vb);
                case Op.Hw:
                {
                    // Перестановка перестановки — одна перестановка. Между ними могло быть чтение нулевого элемента как числа.
                    if ((HwForm)_f.Ins[id].Sub != HwForm.Unary || Hw.Op(_f.Ins[id]) != SseOp.Pshufd || Hw.Imm(_f.Ins[id]) is var outer && outer < 0)
                        return id;
                    int inner = a;
                    if (Reinterpret(inner) && Reinterpret(_f.Ins[inner].A) && _f.Ins[_f.Ins[inner].A].Ty is Ty.F32 or Ty.F64)
                    {
                        // Верны только элементы самого числа.
                        int limit = _f.Ins[_f.Ins[inner].A].Ty == Ty.F32 ? 1 : 2;
                        for (int k = 0; k < 4; k++)
                        {
                            if ((outer >> k * 2 & 3) >= limit)
                                return id;
                        }
                        inner = _f.Ins[_f.Ins[inner].A].A;
                    }
                    if (_f.Ins[inner].Ty != Ty.V128)
                        return id;
                    if (_f.Ins[inner].Op == Op.Hw && (HwForm)_f.Ins[inner].Sub == HwForm.Unary && Hw.Op(_f.Ins[inner]) == SseOp.Pshufd && Hw.Imm(_f.Ins[inner]) is >= 0 and var first)
                    {
                        int both = 0;
                        for (int k = 0; k < 4; k++)
                            both |= (first >> (outer >> k * 2 & 3) * 2 & 3) << k * 2;
                        outer = both;
                        inner = _f.Ins[inner].A;
                    }
                    if (inner == a)
                        return id;
                    ref Ins shuffle = ref _f.Ins[id];
                    shuffle.A = inner;
                    shuffle.Imm = Hw.Pack(SseOp.Pshufd, outer);
                    return id;
                }
                case Op.Bits:
                    if (_f.Ins[a].Op == Op.Bits && _f.Ins[_f.Ins[a].A].Ty == ty)
                        return _f.Ins[a].A;
                    if (_f.Ins[a].Op == Op.ConstF)
                        return Const(_f.Ins[a].Imm, ty);
                    if (ca)
                        return New(Op.ConstF, ty, imm: va);
                    return id;
                case Op.I2F:
                    if (ca)
                        return New(Op.ConstF, ty, imm: ty == Ty.F64 ? BitConverter.DoubleToInt64Bits((int)va) : BitConverter.SingleToInt32Bits((int)va));
                    return id;
                case Op.F2F:
                    if (_f.Ins[a].Op == Op.ConstF)
                        return New(Op.ConstF, ty, imm: ty == Ty.F64 ? BitConverter.DoubleToInt64Bits(BitConverter.Int32BitsToSingle((int)_f.Ins[a].Imm)) : BitConverter.SingleToInt32Bits((float)BitConverter.Int64BitsToDouble(_f.Ins[a].Imm)));
                    return id;
                case Op.FAdd: case Op.FMul:
                    // Константа справа: так она остаётся операндом в памяти.
                    if (_f.Ins[a].Op == Op.ConstF && _f.Ins[b].Op != Op.ConstF)
                        (i.A, i.B) = (b, a);
                    return id;
                default:
                    return id;
            }
        }

        private int Extend(int id, int a, bool constant, long value, long max)
        {
            if (constant)
                return Const(value, Ty.I32);
            if (Range(a) is >= 0 and var top && top <= max)
                return a;
            ref Ins x = ref _f.Ins[a];
            // Лишние биты всё равно отрезаются.
            if (x.Op is Op.Sext8 or Op.Zext8 && max == 255 || x.Op is Op.Sext16 or Op.Zext16 && max == 65535)
                _f.Ins[id].A = x.A;
            return id;
        }

        private int Checked(int id, bool ca, long va, bool cb, long vb)
        {
            ref Ins i = ref _f.Ins[id];
            if (cb && vb == 0 && i.Op is Op.AddOvf or Op.SubOvf or Op.AddOvfU or Op.SubOvfU)
                return i.A;
            if (!ca || !cb || i.Ty != Ty.I32)
                return id;
            bool unsigned = i.Op is Op.AddOvfU or Op.SubOvfU or Op.MulOvfU;
            long x = unsigned ? (uint)va : va, y = unsigned ? (uint)vb : vb;
            ulong product = (ulong)x * (ulong)y;
            long r = i.Op switch { Op.AddOvf or Op.AddOvfU => x + y, Op.SubOvf or Op.SubOvfU => x - y, _ => unsigned && product > uint.MaxValue ? -1 : x * y };
            return unsigned ? r is >= 0 and <= uint.MaxValue ? Const((int)r, Ty.I32) : id : r is >= int.MinValue and <= int.MaxValue ? Const(r, Ty.I32) : id;
        }

        private int Arithmetic(int id)
        {
            ref Ins i = ref _f.Ins[id];
            Op op = i.Op;
            Ty ty = i.Ty;
            int a = i.A, b = i.B;
            bool ca = IsConst(a, out long va), cb = IsConst(b, out long vb);
            if (ca && cb && Importer.Fold(op, ty, va, vb, out long folded))
                return Const(folded, ty);
            if (ca && op is Op.Add or Op.Mul or Op.And or Op.Or or Op.Xor && ca && !cb)
            {
                (i.A, i.B) = (b, a);
                (a, b, va, vb, ca, cb) = (b, a, vb, va, false, true);
            }
            ref Ins x = ref _f.Ins[a];
            bool same = x.Ty == ty;
            if (cb)
            {
                // Всё, что ниже, проверяет только правую константу.
                switch (op)
                {
                    case Op.Add or Op.Sub:
                        if (vb == 0)
                            return same ? a : New(Op.Mov, ty, a);
                        if (op == Op.Sub)
                            return New(Op.Add, ty, a, Const(-vb, ty == Ty.I32 ? Ty.I32 : Ty.I64));
                        if (x.Op == Op.Add && IsConst(x.B, out long inner) && !(x.Ty == Ty.Ref))
                        {
                            long sum = inner + vb;
                            int from = x.A;
                            if ((ty == Ty.I32 ? (int)sum : sum) == 0)
                                return _f.Ins[from].Ty == ty ? from : New(Op.Mov, ty, from);
                            return New(Op.Add, ty, from, Const(sum, ty == Ty.I32 ? Ty.I32 : Ty.I64));
                        }
                        if (x.Op == Op.LclAddr)
                            return New(Op.LclAddr, ty, x.A, imm: x.Imm + vb);
                        break;
                    case Op.Mul:
                        if (vb == 0)
                            return Const(0, ty);
                        if (vb == 1)
                            return a;
                        if (vb == -1)
                            return New(Op.Neg, ty, a);
                        if (vb > 0 && BitOperations.IsPow2(vb))
                            return New(Op.Shl, ty, a, Const(BitOperations.TrailingZeroCount(vb), Ty.I32));
                        if (vb is 3 or 5 or 9)
                            return New(Op.Lea, ty, a, a, scale: (byte)(vb - 1));
                        break;
                    case Op.And:
                    {
                        if (vb == 0)
                            return Const(0, ty);
                        if (vb == -1)
                            return a;
                        if (x.Op == Op.And && IsConst(x.B, out long mask))
                            return New(Op.And, ty, x.A, Const(mask & vb, ty));
                        long top = Range(a);
                        if (top >= 0 && vb > 0 && BitOperations.IsPow2(vb + 1) && top <= vb)
                            return a;
                        break;
                    }
                    case Op.Or or Op.Xor or Op.Shl or Op.Shr or Op.Sar or Op.Rol or Op.Ror when vb == 0:
                        return a;
                    case Op.Or when vb == -1:
                        return Const(-1, ty);
                    case Op.Shl or Op.Shr or Op.Sar when x.Op == op && IsConst(x.B, out long before) && before + vb < (ty == Ty.I32 ? 32 : 64):
                        return New(op, ty, x.A, Const(before + vb, Ty.I32));
                    case Op.DivU or Op.RemU when vb != 0:
                    {
                        ulong d = ty == Ty.I32 ? (uint)vb : (ulong)vb;
                        if (BitOperations.IsPow2(d))
                            return op == Op.DivU ? New(Op.Shr, ty, a, Const(BitOperations.Log2(d), Ty.I32)) : New(Op.And, ty, a, Const((long)(d - 1), ty));
                        int q = MagicU(a, d, ty);
                        if (q != 0)
                            return op == Op.DivU ? q : New(Op.Sub, ty, a, New(Op.Mul, ty, q, b));
                        i = ref _f.Ins[id];
                        i.Flags |= InsFlags.NonFaulting;
                        break;
                    }
                    case Op.Div or Op.Rem when vb is not (0 or -1):
                    {
                        int q = Magic(a, vb, ty);
                        if (op == Op.Div)
                            return q;
                        return New(Op.Sub, ty, a, vb is int.MinValue or long.MinValue || !BitOperations.IsPow2(Math.Abs(vb)) ? New(Op.Mul, ty, q, b) : ScaleBack(q, vb, ty));
                    }
                }
                return id;
            }
            if (a == b)
            {
                switch (op)
                {
                    case Op.Sub or Op.Xor: return Const(0, ty);
                    case Op.And or Op.Or: return a;
                }
            }
            if (ca && va == 0)
            {
                if (op == Op.Sub)
                    return New(Op.Neg, ty, b);
                if (op is Op.Shl or Op.Shr or Op.Sar or Op.Rol or Op.Ror)
                    return a;
            }
            // Адрес с масштабом: x + (y << 1..3).
            if (op == Op.Add && ty != Ty.I32)
            {
                ref Ins y = ref _f.Ins[b];
                if (y.Op == Op.Shl && IsConst(y.B, out long shift) && shift is > 0 and < 4 && y.Ty == Ty.I64)
                    return New(Op.Lea, ty, a, y.A, scale: (byte)(1 << (int)shift));
            }
            return id;
        }

        private int ScaleBack(int q, long d, Ty ty)
        {
            int shifted = New(Op.Shl, ty, q, Const(BitOperations.TrailingZeroCount(Math.Abs(d)), Ty.I32));
            return d < 0 ? New(Op.Neg, ty, shifted) : shifted;
        }

        /// <summary>Деление на константу со знаком: умножение на обратное или сдвиг с поправкой.</summary>
        private int Magic(int a, long d, Ty ty)
        {
            int bits = ty == Ty.I32 ? 32 : 64;
            if (d == 1)
                return a;
            ulong abs = d == long.MinValue ? 1UL << 63 : (ulong)Math.Abs(d);
            if (BitOperations.IsPow2(abs))
            {
                int shift = BitOperations.Log2(abs);
                int sign = shift == 1 ? a : New(Op.Sar, ty, a, Const(bits - 1, Ty.I32));
                int bias = New(Op.Shr, ty, sign, Const(bits - shift, Ty.I32));
                int q = New(Op.Sar, ty, New(Op.Add, ty, a, bias), Const(shift, Ty.I32));
                return d < 0 ? New(Op.Neg, ty, q) : q;
            }
            // Hacker's Delight, глава 10: множитель и сдвиг.
            BigInteger two = BigInteger.One << (bits - 1);
            BigInteger ad = abs, t = two + (d < 0 ? 1 : 0), anc = t - 1 - t % ad;
            int p = bits - 1;
            BigInteger q1 = two / anc, r1 = two - q1 * anc, q2 = two / ad, r2 = two - q2 * ad, delta;
            do
            {
                p++;
                q1 *= 2; r1 *= 2;
                if (r1 >= anc) { q1++; r1 -= anc; }
                q2 *= 2; r2 *= 2;
                if (r2 >= ad) { q2++; r2 -= ad; }
                delta = ad - r2;
            } while (q1 < delta || (q1 == delta && r1 == 0));
            BigInteger m = q2 + 1;
            if (d < 0)
                m = -m;
            BigInteger mod = BigInteger.One << bits;
            m = ((m % mod) + mod) % mod;
            if (m >= two)
                m -= mod;
            long mul = (long)m;
            int s = p - bits;
            int high;
            if (ty == Ty.I32)
            {
                // Произведение 32 на 32 помещается в 64 бита.
                int wide = New(Op.Mul, Ty.I64, New(Op.Sext32, Ty.I64, a), Const(mul, Ty.I64));
                if (d > 0 && mul >= 0 || d < 0 && mul < 0)
                {
                    int hi = New(Op.Trunc, Ty.I32, New(Op.Sar, Ty.I64, wide, Const(32 + s, Ty.I32)));
                    return New(Op.Add, ty, hi, New(Op.Shr, ty, d > 0 ? a : hi, Const(31, Ty.I32)));
                }
                high = New(Op.Trunc, Ty.I32, New(Op.Shr, Ty.I64, wide, Const(32, Ty.I32)));
            }
            else
            {
                high = New(Op.MulHi, ty, a, Const(mul, ty));
            }
            if (d > 0 && mul < 0)
                high = New(Op.Add, ty, high, a);
            else if (d < 0 && mul > 0)
                high = New(Op.Sub, ty, high, a);
            if (s != 0)
                high = New(Op.Sar, ty, high, Const(s, Ty.I32));
            return New(Op.Add, ty, high, New(Op.Shr, ty, high, Const(bits - 1, Ty.I32)));
        }

        private int MagicU(int a, ulong d, Ty ty)
        {
            int bits = ty == Ty.I32 ? 32 : 64;
            // Множитель ceil(2^(bits+s) / d): точен, если ошибка не больше 2^s.
            for (int s = 0; s <= BitOperations.Log2(d) + 1; s++)
            {
                BigInteger power = BigInteger.One << (bits + s);
                BigInteger m = (power + d - 1) / d;
                if (m * d - power > BigInteger.One << s || m >= BigInteger.One << (bits + 1))
                    continue;
                if (m < BigInteger.One << bits)
                {
                    if (ty == Ty.I32)
                    {
                        int wide = New(Op.Mul, Ty.I64, New(Op.Zext32, Ty.I64, a), Const((long)(ulong)m, Ty.I64));
                        // Множитель меньше 2^32, операнд тоже: 64 битов хватает.
                        return New(Op.Trunc, Ty.I32, New(Op.Shr, Ty.I64, wide, Const(32 + s, Ty.I32)));
                    }
                    int high = New(Op.MulHiU, ty, a, Const((long)(ulong)m, ty));
                    return s == 0 ? high : New(Op.Shr, ty, high, Const(s, Ty.I32));
                }
                // Множитель на бит длиннее слова: ((x - h) / 2 + h) >> (s - 1).
                ulong low = (ulong)(m - (BigInteger.One << bits));
                int h;
                if (ty == Ty.I32)
                    h = New(Op.Trunc, Ty.I32, New(Op.Shr, Ty.I64, New(Op.Mul, Ty.I64, New(Op.Zext32, Ty.I64, a), Const((long)low, Ty.I64)), Const(32, Ty.I32)));
                else
                    h = New(Op.MulHiU, ty, a, Const((long)low, ty));
                int half = New(Op.Shr, ty, New(Op.Sub, ty, a, h), Const(1, Ty.I32));
                int sum = New(Op.Add, ty, half, h);
                return s == 1 ? sum : New(Op.Shr, ty, sum, Const(s - 1, Ty.I32));
            }
            return 0;
        }

        private int Compare(int id)
        {
            ref Ins i = ref _f.Ins[id];
            Cond cond = i.Cond;
            int a = i.A, b = i.B;
            if (cond.IsFloatCond())
                return id;
            bool ca = IsConst(a, out long va), cb = IsConst(b, out long vb);
            if (ca && cb)
                return Const(Importer.FoldCmp(cond, _f.Ins[a].Ty != Ty.I32, va, vb) ? 1 : 0, Ty.I32);
            if (a == b)
                return Const(cond is Cond.Eq or Cond.Le or Cond.Ge or Cond.LeU or Cond.GeU ? 1 : 0, Ty.I32);
            if (ca)
            {
                cond = cond.Swap();
                (a, b, vb, cb) = (b, a, va, true);
                (i.A, i.B, i.Sub) = (a, b, (byte)cond);
            }
            if (!cb)
                return id;
            ref Ins x = ref _f.Ins[a];
            if (vb == 0)
            {
                if (cond is Cond.Eq or Cond.Ne)
                {
                    if (IsNonNull(a) && x.Ty.Is64())
                        return Const(cond == Cond.Ne ? 1 : 0, Ty.I32);
                    if (x.Op == Op.Cmp)
                        return cond == Cond.Ne ? a : New(Op.Cmp, Ty.I32, x.A, x.B, sub: (byte)x.Cond.Negate());
                    if (x.Op is Op.Zext32 or Op.Sext32 or Op.Mov && _f.Ins[x.A].Ty == Ty.I32)
                        return New(Op.Cmp, Ty.I32, x.A, Const(0, Ty.I32), sub: (byte)cond);
                }
                if (cond is Cond.GtU)
                    return New(Op.Cmp, Ty.I32, a, b, sub: (byte)Cond.Ne);
                if (cond is Cond.LeU)
                    return New(Op.Cmp, Ty.I32, a, b, sub: (byte)Cond.Eq);
                if (cond is Cond.GeU or Cond.LtU)
                    return Const(cond == Cond.GeU ? 1 : 0, Ty.I32);
            }
            if (x.Op == Op.Cmp && vb == 1 && cond is Cond.Eq or Cond.Ne && x.Op == Op.Cmp && vb == 1)
                return cond == Cond.Eq ? a : New(Op.Cmp, Ty.I32, x.A, x.B, sub: (byte)x.Cond.Negate());
            long top = Range(a);
            if (top >= 0 && vb >= 0 && (x.Ty != Ty.I32 || top <= int.MaxValue))
            {
                if (vb > top)
                {
                    switch (cond)
                    {
                        case Cond.Lt or Cond.LtU or Cond.Le or Cond.LeU or Cond.Ne: return Const(1, Ty.I32);
                        case Cond.Gt or Cond.GtU or Cond.Ge or Cond.GeU or Cond.Eq: return Const(0, Ty.I32);
                    }
                }
                if (vb == 0 && cond is Cond.Lt or Cond.Ge && vb == 0)
                    return Const(cond == Cond.Ge ? 1 : 0, Ty.I32);
            }
            return id;
        }

        // ---------- Мёртвый код ----------

        private readonly Stack<int> _work = new();

        public void RemoveDead()
        {
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                    _f.Ins[id].Uses = 0;
            }
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    if (Operands.HasEffect(_f.Ins[id]))
                        Need(id);
                }
            }
            while (_work.TryPop(out int id))
            {
                ref Ins i = ref _f.Ins[id];
                if (i.Op == Op.Phi)
                {
                    for (int k = 0; k < i.B; k++)
                        Need(_f.PhiArgs[i.A + k]);
                    continue;
                }
                int count = Operands.Count(i);
                for (int k = 0; k < count; k++)
                {
                    int op = Operands.At(ref i, k);
                    if (op != 0)
                        Need(op);
                }
            }
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0;)
                {
                    int next = _f.Ins[id].Next;
                    if (_f.Ins[id].Uses == 0)
                        _f.Remove(id);
                    id = next;
                }
            }

            void Need(int id)
            {
                ref Ins i = ref _f.Ins[id];
                if (i.Uses == 0)
                    _work.Push(id);
                if (i.Uses < ushort.MaxValue)
                    i.Uses++;
            }
        }
    }
}
