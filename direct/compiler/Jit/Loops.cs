// Форма графа: слияние блоков, цикл с проверкой внизу и отдельным входом, вынос неизменного из циклов, проверки статических конструкторов.
using System;
using System.Collections.Generic;

using ILCompiler.DependencyAnalysis;

namespace Sfah.Direct
{
    internal sealed class Loops(Func f, Flow flow)
    {
        private readonly Func _f = f;
        private readonly Flow _flow = flow;

        // ---------- Слияние ----------

        /// <summary>До SSA: пустые блоки обходятся стороной, цепочки сливаются, у циклов появляется вход, а проверка уходит вниз.</summary>
        public void Shape()
        {
            // Граф пересчитывается, только если проход его тронул.
            if (Skip())
                _flow.Compute();
            if (Merge())
                _flow.Compute();
            Chill();
            if (Invert())
                _flow.Compute();
        }

        private bool Empty(Block b) => b.First == b.Last && b.First != 0 && _f.Ins[b.First].Op == Op.Jump;

        private bool Skip()
        {
            bool any = false;
            foreach (Block b in _flow.Live)
            {
                if (Flow.IsRoot(b) || !Empty(b))
                    continue;
                Block to = _f.Blocks[b.Succ[0]];
                if (to == b || to.Funclet != b.Funclet || to.IsFilter != b.IsFilter || Flow.IsRoot(to))
                    continue;
                foreach (int p in b.Preds)
                {
                    Block from = _f.Blocks[p];
                    if (from == b || from.Funclet != to.Funclet || _f.Ins[from.Last].Op is not (Op.Jump or Op.Br or Op.Switch))
                        continue;
                    Redirect(from, b.Id, to.Id);
                    to.Preds.Add(p);
                    any = true;
                    if (_f.Ins[from.Last].Op == Op.Br && from.Succ[0] == from.Succ[1])
                    {
                        ref Ins br = ref _f.Ins[from.Last];
                        br.Op = Op.Jump;
                        br.A = 0;
                        from.Succ = [to.Id];
                    }
                }
            }
            return any;
        }

        private static void Redirect(Block from, int old, int now)
        {
            int[] succ = [.. from.Succ];
            for (int k = 0; k < succ.Length; k++)
            {
                if (succ[k] == old)
                    succ[k] = now;
            }
            from.Succ = succ;
        }

        /// <summary>Блок и его единственный преемник, у которого нет других входов, становятся одним. Предшественники остаются на своих местах, поэтому годится и для SSA.</summary>
        public bool Merge()
        {
            bool any = false;
            foreach (Block b in _flow.Live)
            {
                if (!b.Reachable)
                    continue;
                while (b.Last != 0 && _f.Ins[b.Last].Op == Op.Jump)
                {
                    Block s = _f.Blocks[b.Succ[0]];
                    if (s == b || s.Preds.Count != 1 || Flow.IsRoot(s) || s.Try != b.Try || s.Handler != b.Handler || s.Funclet != b.Funclet || s.IsFilter != b.IsFilter || s.Cold != b.Cold
                        || s.First == 0 || _f.Ins[s.First].Op == Op.Phi)
                        break;
                    _f.Remove(b.Last);
                    if (b.Last == 0)
                    {
                        b.First = s.First;
                    }
                    else
                    {
                        _f.Ins[b.Last].Next = s.First;
                        _f.Ins[s.First].Prev = b.Last;
                    }
                    b.Last = s.Last;
                    for (int id = s.First; id != 0; id = _f.Ins[id].Next)
                        _f.Ins[id].Block = b.Id;
                    b.Succ = s.Succ;
                    foreach (int t in s.Succ)
                    {
                        List<int> preds = _f.Blocks[t].Preds;
                        for (int k = 0; k < preds.Count; k++)
                        {
                            if (preds[k] == s.Id)
                                preds[k] = b.Id;
                        }
                    }
                    s.First = s.Last = 0;
                    s.Succ = [];
                    s.Reachable = false;
                    s.Preds.Clear();
                    any = true;
                }
            }
            return any;
        }

        // Блок, из которого путь только к исключению, лежит в стороне.
        private void Chill()
        {
            for (int n = _flow.RpoCount - 1; n > 0; n--)
            {
                Block b = _flow.Rpo[n];
                if (b.Cold || Flow.IsRoot(b) || b.Last == 0)
                    continue;
                bool cold = _f.Ins[b.Last].Op == Op.Unreachable;
                if (!cold && b.Succ.Length != 0 && _f.Ins[b.Last].Op is Op.Jump or Op.Br)
                {
                    cold = true;
                    foreach (int s in b.Succ)
                        cold &= _f.Blocks[s].Cold && _f.Blocks[s].Rpo > n;
                }
                b.Cold = cold;
            }
        }

        // ---------- Вход в цикл ----------

        private const int MaxHead = 24;

        private bool Invert()
        {
            var heads = new List<Block>();
            foreach (Block b in _flow.Live)
            {
                if (b.IsLoopHead && !Flow.IsRoot(b))
                    heads.Add(b);
            }
            if (heads.Count == 0)
                return false;
            // Из каких блоков значения используются в других: такой заголовок повторить нельзя.
            var leaks = new bool[_f.Blocks.Count];
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    ref Ins i = ref _f.Ins[id];
                    int count = Operands.Count(i);
                    for (int k = 0; k < count; k++)
                    {
                        int op = Operands.At(ref i, k);
                        if (op != 0 && _f.Ins[op].Block != b.Id)
                            leaks[_f.Ins[op].Block] = true;
                    }
                }
            }
            foreach (Block head in heads)
            {
                var entries = new List<int>();
                foreach (int p in head.Preds)
                {
                    if (!_flow.InLoop(_f.Blocks[p], head) && !entries.Contains(p))
                        entries.Add(p);
                }
                if (entries.Count == 0)
                    continue;
                Block before = Like(head, head.LoopHead);
                Jump(before);
                Block first = before;
                if (Body(head, leaks) is { } body)
                {
                    Block guard = first = Like(head, head.LoopHead);
                    Copy(head, guard);
                    Block start = body;
                    if (body.IsLoopHead || Flow.IsRoot(body) || body.Preds.Count != 1)
                    {
                        // У вложенного цикла свой заголовок, у внешнего свой.
                        start = Like(head, head.Id);
                        Jump(start);
                        start.Succ = [body.Id];
                        body.Preds.Remove(head.Id);
                        body.Preds.Add(start.Id);
                        Redirect(head, body.Id, start.Id);
                        start.Preds.Add(head.Id);
                    }
                    guard.Succ = [.. head.Succ];
                    Redirect(guard, start.Id, before.Id);
                    foreach (int s in guard.Succ)
                        _f.Blocks[s].Preds.Add(guard.Id);
                    before.Succ = [start.Id];
                    start.Preds.Add(before.Id);
                }
                else
                {
                    before.Succ = [head.Id];
                    head.Preds.Add(before.Id);
                }
                foreach (int p in entries)
                {
                    Redirect(_f.Blocks[p], head.Id, first.Id);
                    head.Preds.Remove(p);
                    first.Preds.Add(p);
                }
            }
            return true;
        }

        private Block Like(Block b, int loop)
        {
            Block n = _f.NewBlock();
            (n.Try, n.Handler, n.Funclet, n.IsFilter, n.Cold, n.LoopHead, n.IlOffset, n.Reachable) = (b.Try, b.Handler, b.Funclet, b.IsFilter, b.Cold, loop, b.IlOffset, true);
            return n;
        }

        private void Jump(Block b) => _f.Append(b, _f.NewIns(Op.Jump, Ty.Void));

        /// <summary>Первый блок тела, если проверку наверху можно повторить перед циклом.</summary>
        private Block Body(Block head, bool[] leaks)
        {
            if (_f.Ins[head.Last].Op != Op.Br || leaks[head.Id] || head.Cold)
                return null;
            Block yes = _f.Blocks[head.Succ[0]], no = _f.Blocks[head.Succ[1]];
            bool inside = _flow.InLoop(yes, head);
            if (inside == _flow.InLoop(no, head))
                return null;
            Block body = inside ? yes : no;
            if (body == head)
                return null;
            int count = 0;
            for (int id = head.First; id != 0; id = _f.Ins[id].Next)
            {
                ref Ins i = ref _f.Ins[id];
                if (++count > MaxHead || i.Op is Op.Call && !((CallInfo)i.Sym).Pure || i.Op is Op.RetHi or Op.CatchArg or Op.Param or Op.LocAlloc or Op.Phi)
                    return null;
            }
            return body;
        }

        private void Copy(Block from, Block to)
        {
            Span<(int Old, int New)> map = stackalloc (int, int)[MaxHead];
            int count = 0;
            for (int id = from.First; id != 0; id = _f.Ins[id].Next)
            {
                int copy = _f.NewIns(Op.Nop, Ty.Void);
                _f.Ins[copy] = _f.Ins[id];
                ref Ins i = ref _f.Ins[copy];
                if (i.Op == Op.Call)
                    i.Sym = ((CallInfo)i.Sym).Clone();
                int operands = Operands.Count(i);
                for (int k = 0; k < operands; k++)
                {
                    ref int op = ref Operands.At(ref i, k);
                    if (op == 0)
                        continue;
                    foreach ((int old, int now) in map[..count])
                    {
                        if (old == op)
                        {
                            op = now;
                            break;
                        }
                    }
                }
                map[count++] = (id, copy);
                _f.Append(to, copy);
            }
        }

        // ---------- Вынос ----------

        /// <summary>Поднимает из циклов то, что в них не меняется. Изнутри наружу: вынесенное из внутреннего цикла поднимается дальше.</summary>
        public bool Hoist(Optimizer facts)
        {
            bool any = false;
            facts.Prepare();
            int budget = 400;
            for (int n = _flow.RpoCount - 1; n >= 0 && budget > 0; n--)
            {
                Block head = _flow.Rpo[n];
                if (!head.IsLoopHead || Flow.IsRoot(head) || head.Cold)
                    continue;
                budget--;
                Block before = null;
                foreach (int p in head.Preds)
                {
                    Block b = _f.Blocks[p];
                    if (_flow.InLoop(b, head))
                        continue;
                    if (before != null || b.Succ.Length != 1 || _f.Ins[b.Last].Op != Op.Jump)
                    {
                        before = null;
                        break;
                    }
                    before = b;
                }
                if (before == null || before.Try != head.Try || before.Handler != head.Handler)
                    continue;
                any |= Hoist(head, before, facts);
            }
            return any;
        }

        private bool Hoist(Block head, Block before, Optimizer facts)
        {
            byte dirty = facts.Dirty(head);
            bool any = false;
            for (int n = head.Rpo; n < _flow.RpoCount; n++)
            {
                Block b = _flow.Rpo[n];
                if (b.Cold || !_flow.InLoop(b, head))
                    continue;
                // Начало заголовка выполняется всегда, и до него в цикле ничего не случилось: оттуда можно поднять и то, что бросает.
                bool always = b == head;
                for (int id = b.First; id != 0;)
                {
                    int next = _f.Ins[id].Next;
                    if (Movable(id, head, always, dirty, facts))
                    {
                        _f.Remove(id, keep: true);
                        _f.InsertBefore(before.Last, id);
                        any = true;
                    }
                    else if (Operands.HasEffect(_f.Ins[id]))
                    {
                        always = false;
                    }
                    id = next;
                }
            }
            return any;
        }

        private bool Movable(int id, Block head, bool always, byte dirty, Optimizer facts)
        {
            ref Ins i = ref _f.Ins[id];
            switch (i.Op)
            {
                case Op.Load:
                    if (i.Has(InsFlags.Volatile) || !i.Has(InsFlags.Invariant) && (dirty & (facts.Private(i.A) ? 2 : 1)) != 0)
                        return false;
                    // Из-под условия читать раньше времени можно только статики: их адрес верен всегда.
                    if (!always && (i.B != 0 || !Fixed(i.A)))
                        return false;
                    break;
                case Op.NullCheck: case Op.BoundsCheck:
                    if (!always)
                        return false;
                    break;
                case Op.Call:
                {
                    var call = (CallInfo)i.Sym;
                    // Тригонометрия и степени дороги: раньше времени их не считают.
                    if (!call.Pure || (call.Init || call.Ret.IsFloat()) && !always)
                        return false;
                    break;
                }
                case Op.Mul: case Op.MulHi: case Op.MulHiU: case Op.FMul: case Op.FAdd: case Op.FSub: case Op.FDiv: case Op.FSqrt: case Op.I2F: case Op.L2F: case Op.F2F:
                    break;
                case Op.Div: case Op.DivU: case Op.Rem: case Op.RemU:
                    if (!always && !i.Has(InsFlags.NonFaulting))
                        return false;
                    break;
                default:
                    return false;
            }
            int count = Operands.Count(i);
            for (int k = 0; k < count; k++)
            {
                int op = Operands.At(ref i, k);
                if (op == 0 || !_flow.InLoop(_f.Blocks[_f.Ins[op].Block], head))
                    continue;
                // Константы и адреса повторяются на месте, они ничего не держат.
                if (!Lowering.IsLeaf(_f.Ins[op].Op))
                    return false;
            }
            for (int k = 0; k < count; k++)
            {
                int op = Operands.At(ref _f.Ins[id], k);
                if (op != 0 && _flow.InLoop(_f.Blocks[_f.Ins[op].Block], head))
                {
                    int raised = Raise(op, head);
                    Operands.At(ref _f.Ins[id], k) = raised;
                }
            }
            return true;
        }

        private int Raise(int leaf, Block head)
        {
            int copy = _f.NewIns(Op.Nop, Ty.Void);
            _f.Ins[copy] = _f.Ins[leaf];
            foreach (int p in head.Preds)
            {
                if (!_flow.InLoop(_f.Blocks[p], head))
                    _f.InsertBefore(_f.Blocks[p].Last, copy);
            }
            return copy;
        }

        private bool Fixed(int addr)
        {
            ref Ins a = ref _f.Ins[addr];
            return a.Op is Op.SymAddr or Op.LclAddr || a.Op == Op.Call && ((CallInfo)a.Sym) is { Pure: true, StaticOf: not null } || a.Op == Op.Load && a.Has(InsFlags.Invariant) && _f.Ins[a.A].Op == Op.SymAddr && a.Has(InsFlags.NonNull);
        }

        // ---------- Статические конструкторы ----------

        /// <summary>Вызов за базой статиков превращается в проверку «уже готово», сам вызов уходит в холодный блок.</summary>
        public bool OpenStatics(Func<CallInfo, (ISymbolNode Flag, int Offset, ISymbolNode Base, bool Indirect)?> look)
        {
            bool any = false;
            foreach (Block start in _flow.Live.ToArray())
            {
                Block b = start;
                if (b.Cold)
                    continue;
                for (int id = b.First; id != 0;)
                {
                    int next = _f.Ins[id].Next;
                    if (_f.Ins[id].Op == Op.Call && _f.Ins[id].Sym is CallInfo { StaticOf: not null, ArgCount: 0 } call && look(call) is { } found)
                    {
                        b = Open(b, id, call, found);
                        any = true;
                    }
                    id = next;
                }
            }
            return any;
        }

        private Block Open(Block b, int id, CallInfo call, (ISymbolNode Flag, int Offset, ISymbolNode Base, bool Indirect) found)
        {
            Block cold = Like(b, b.LoopHead), rest = Like(b, b.LoopHead);
            cold.Cold = true;
            // Конец блока, начиная с этого вызова, уходит в новый блок.
            rest.First = id;
            rest.Last = b.Last;
            b.Last = _f.Ins[id].Prev;
            if (b.Last != 0)
                _f.Ins[b.Last].Next = 0;
            else
                b.First = 0;
            _f.Ins[id].Prev = 0;
            for (int k = rest.First; k != 0; k = _f.Ins[k].Next)
                _f.Ins[k].Block = rest.Id;
            rest.Succ = b.Succ;
            foreach (int s in rest.Succ)
            {
                List<int> preds = _f.Blocks[s].Preds;
                for (int k = 0; k < preds.Count; k++)
                {
                    if (preds[k] == b.Id)
                        preds[k] = rest.Id;
                }
            }
            // Условие: слово перед базой ещё не обнулено.
            int flag = Add(b, Op.SymAddr, Ty.I64, sym: found.Flag);
            int word = Add(b, Op.Load, Ty.I64, flag, imm: found.Offset, sub: (byte)Mem.I64, flags: InsFlags.NonFaulting);
            int zero = Add(b, Op.Const, Ty.I64);
            int test = Add(b, Op.Cmp, Ty.I32, word, zero, sub: (byte)Cond.Ne);
            Add(b, Op.Br, Ty.Void, test);
            b.Succ = [cold.Id, rest.Id];
            cold.Preds.Add(b.Id);
            CallInfo run = call.Clone();
            (run.Pure, run.Init, run.StaticOf) = (false, false, null);
            Add(cold, Op.Call, call.Ret, sym: run, flags: InsFlags.Unused);
            Jump(cold);
            cold.Succ = [rest.Id];
            rest.Preds.Add(b.Id);
            rest.Preds.Add(cold.Id);
            ref Ins i = ref _f.Ins[id];
            if (found.Base == null)
            {
                _f.Remove(id);
                return rest;
            }
            if (!found.Indirect)
            {
                (i.Op, i.Ty, i.A, i.B, i.C, i.Imm, i.Sym, i.Sub) = (Op.SymAddr, Ty.I64, 0, 0, 0, 0, found.Base, 0);
                return rest;
            }
            int at = _f.NewIns(Op.SymAddr, Ty.I64);
            _f.Ins[at].Sym = found.Base;
            _f.InsertBefore(id, at);
            i = ref _f.Ins[id];
            (i.Op, i.A, i.B, i.C, i.Imm, i.Sym, i.Sub) = (Op.Load, at, 0, 0, 0, null, (byte)(i.Ty == Ty.Ref ? Mem.Ref : Mem.I64));
            i.Flags = InsFlags.NonFaulting | InsFlags.Invariant | InsFlags.NonNull;
            return rest;
        }

        private int Add(Block b, Op op, Ty ty, int a = 0, int bb = 0, long imm = 0, byte sub = 0, object sym = null, InsFlags flags = 0)
        {
            int id = _f.NewIns(op, ty);
            ref Ins i = ref _f.Ins[id];
            (i.A, i.B, i.Imm, i.Sub, i.Sym, i.Flags) = (a, bb, imm, sub, sym, flags);
            _f.Append(b, id);
            return id;
        }
    }
}
