// Граф управления: достижимость, порядок обхода, доминаторы, циклы, порядок блоков в коде.
using System;
using System.Collections.Generic;

namespace Sfah.Direct
{
    /// <summary>Операнды инструкции по порядку, с правом замены.</summary>
    internal static class Operands
    {
        // Какие из полей A, B, C — значения.
        private static readonly byte[] s_mask = Build();

        private static byte[] Build()
        {
            var mask = new byte[(int)Op.Count];
            Array.Fill(mask, (byte)7);
            foreach (Op op in (ReadOnlySpan<Op>)[Op.Nop, Op.Const, Op.ConstF, Op.ConstV, Op.SymAddr, Op.TlsAddr, Op.Param, Op.LclAddr, Op.CatchArg, Op.Undef, Op.LdVar, Op.Phi, Op.Call, Op.Jump])
                mask[(int)op] = 0;
            mask[(int)Op.StVar] = 4;
            return mask;
        }

        public static int Count(in Ins i) => i.Op == Op.Call ? ((CallInfo)i.Sym).ArgCount + 2 : 3;

        /// <summary>Ноль означает, что операнда нет.</summary>
        public static ref int At(ref Ins i, int k)
        {
            if (i.Op == Op.Call)
            {
                var call = (CallInfo)i.Sym;
                if (k == 0)
                    return ref call.CellVal;
                if (k == 1)
                    return ref call.TargetVal;
                return ref call.Args[k - 2].Val;
            }
            if ((s_mask[(int)i.Op] >> k & 1) == 0)
                return ref s_none;
            if (k == 0)
                return ref i.A;
            if (k == 1)
                return ref i.B;
            return ref i.C;
        }

        // Место для «нет операнда». Никто не пишет в него ничего, кроме нуля.
        [ThreadStatic] private static int s_none;

        public static bool IsTerminator(Op op) => op >= Op.Jump && op < Op.Count;

        /// <summary>Инструкция, которую нельзя выбросить, даже если результат не нужен.</summary>
        public static bool HasEffect(in Ins i)
        {
            switch (i.Op)
            {
                case Op.StVar: case Op.Store: case Op.StoreRef: case Op.CopyBlk: case Op.ZeroBlk: case Op.NullCheck: case Op.BoundsCheck: case Op.CheckOvf: case Op.CheckDivZero:
                case Op.AddOvf: case Op.SubOvf: case Op.MulOvf: case Op.AddOvfU: case Op.SubOvfU: case Op.MulOvfU:
                case Op.Xchg: case Op.Xadd: case Op.CmpXchg: case Op.LockAnd: case Op.LockOr: case Op.LockXor: case Op.Fence: case Op.Pause:
                case Op.LocAlloc: case Op.GcPoll: case Op.KeepAlive: case Op.CatchArg: case Op.Param:
                    return true;
                case Op.Load:
                    return !i.Has(InsFlags.NonFaulting) || i.Has(InsFlags.Volatile);
                case Op.Hw:
                    return Hw.Form(i) == HwForm.Divide;
                case Op.Div: case Op.DivU: case Op.Rem: case Op.RemU:
                    return !i.Has(InsFlags.NonFaulting);
                case Op.Call:
                    var call = (CallInfo)i.Sym;
                    return !call.Pure && !call.NoSideEffects || call.Init || call.Jump;
                default:
                    return IsTerminator(i.Op);
            }
        }
    }

    internal sealed class Flow(Func f)
    {
        private readonly Func _f = f;
        private readonly List<int> _post = [];
        private readonly List<(Block Block, int Next)> _stack = [];
        private readonly List<int> _roots = [];
        private readonly Stack<int> _work = new();
        private bool[] _seen = [];

        /// <summary>Блоки в обратном порядке завершения обхода: каждый стоит после своего доминатора.</summary>
        public Block[] Rpo = [];
        public int RpoCount;

        public static bool IsRoot(Block b) => b.Id == 0 || b.IsHandlerEntry || b.ReloadsFrame;

        /// <summary>Считает всё заново: достижимость, предшественников, доминаторы и циклы.</summary>
        public void Compute()
        {
            Order(null);
            foreach (Block b in Live)
                b.Preds.Clear();
            foreach (Block b in Live)
            {
                if (Normal(b))
                {
                    foreach (int s in b.Succ)
                        _f.Blocks[s].Preds.Add(b.Id);
                }
            }
            Dominators();
            Loops();
        }

        public ReadOnlySpan<Block> Live => Rpo.AsSpan(0, RpoCount);

        /// <summary>Переход из catch идёт через среду: значения регистров по нему не передаются.</summary>
        public bool Normal(Block b) => b.Last == 0 || _f.Ins[b.Last].Op != Op.CatchRet;

        // Обход в глубину. Со вторым проходом сначала посещаются выходы из цикла: так тело цикла ложится подряд.
        private void Order(int[] depths)
        {
            int n = _f.Blocks.Count;
            if (_seen.Length < n)
                _seen = new bool[n * 2];
            Array.Clear(_seen, 0, n);
            _post.Clear();
            foreach (Block b in _f.Blocks)
                b.Reachable = false;
            // Корни известны не сразу: обработчик нужен, только если достижим его try.
            List<int> roots = _roots;
            roots.Clear();
            roots.Add(0);
            Mark(0, roots);
            for (int i = roots.Count - 1; i >= 0; i--)
                Visit(_f.Blocks[roots[i]], depths);
            RpoCount = _post.Count;
            if (Rpo.Length < RpoCount)
                Rpo = new Block[Math.Max(64, RpoCount * 2)];
            for (int i = 0; i < RpoCount; i++)
            {
                Block b = _f.Blocks[_post[RpoCount - 1 - i]];
                b.Rpo = i;
                Rpo[i] = b;
            }
        }

        private void Mark(int root, List<int> roots)
        {
            Stack<int> work = _work;
            work.Push(root);
            _f.Blocks[root].Reachable = true;
            int lastTry = -1;
            while (work.TryPop(out int id))
            {
                Block b = _f.Blocks[id];
                bool normal = Normal(b);
                foreach (int s in b.Succ)
                {
                    Block to = _f.Blocks[s];
                    if (to.Reachable)
                        continue;
                    to.Reachable = true;
                    if (!normal)
                        roots.Add(s);
                    work.Push(s);
                }
                if (b.Try == lastTry)
                    continue;
                lastTry = b.Try;
                for (int t = b.Try; t >= 0; t = _f.Eh[t].EnclosingTry)
                {
                    for (int c = t; c < _f.Eh.Count; c++)
                    {
                        EhClause eh = _f.Eh[c];
                        if (c != t && eh.SameTryAs != t)
                            continue;
                        Entry(eh.HandlerBlock);
                        if (eh.Kind == EhKind.Filter)
                            Entry(eh.FilterBlock);
                    }
                }
            }

            void Entry(int id)
            {
                Block h = _f.Blocks[id];
                h.IsHandlerEntry = true;
                if (h.Reachable)
                    return;
                h.Reachable = true;
                roots.Add(id);
                work.Push(id);
            }
        }

        private void Visit(Block root, int[] depths)
        {
            if (_seen[root.Id])
                return;
            _seen[root.Id] = true;
            _stack.Add((root, 0));
            while (_stack.Count != 0)
            {
                (Block b, int next) = _stack[^1];
                int count = Normal(b) ? b.Succ.Length : 0;
                if (next == count)
                {
                    _post.Add(b.Id);
                    _stack.RemoveAt(_stack.Count - 1);
                    continue;
                }
                _stack[^1] = (b, next + 1);
                int s = b.Succ[next];
                if (depths != null && count == 2 && Later(_f.Blocks[b.Succ[1]], _f.Blocks[b.Succ[0]], b))
                    s = b.Succ[1 - next];
                if (_seen[s])
                    continue;
                _seen[s] = true;
                _stack.Add((_f.Blocks[s], 0));
            }
        }

        // Правда, если первый блок должен лечь дальше второго: он снаружи цикла или холодный.
        private static bool Later(Block a, Block b, Block from)
        {
            if (a.LoopDepth != b.LoopDepth)
                return a.LoopDepth < b.LoopDepth && a.LoopDepth < from.LoopDepth;
            return false;
        }

        private void Dominators()
        {
            for (int i = 0; i < RpoCount; i++)
            {
                Rpo[i].IDom = -2;
                Rpo[i].DomDepth = 0;
            }
            // Без обратных рёбер все предшественники уже посчитаны, и второй обход ничего не меняет.
            bool changed = true, back = false;
            for (int pass = 0; changed && (pass == 0 || back); pass++)
            {
                changed = false;
                for (int i = 0; i < RpoCount; i++)
                {
                    Block b = Rpo[i];
                    int dom = IsRoot(b) ? -1 : -2;
                    if (dom == -2)
                    {
                        foreach (int p in b.Preds)
                        {
                            if (_f.Blocks[p].IDom == -2)
                            {
                                back = true;
                                continue;
                            }
                            dom = dom == -2 ? p : Meet(dom, p);
                            if (dom == -1)
                                break;
                        }
                    }
                    if (dom != b.IDom)
                    {
                        b.IDom = dom;
                        changed = true;
                    }
                }
            }
            for (int i = 0; i < RpoCount; i++)
                Rpo[i].DomDepth = Rpo[i].IDom < 0 ? 0 : _f.Blocks[Rpo[i].IDom].DomDepth + 1;
        }

        private int Meet(int a, int b)
        {
            while (a != b)
            {
                if (a < 0 || b < 0)
                    return -1;
                if (_f.Blocks[a].Rpo > _f.Blocks[b].Rpo)
                    a = _f.Blocks[a].IDom;
                else
                    b = _f.Blocks[b].IDom;
            }
            return a;
        }

        public bool Dominates(Block a, Block b)
        {
            while (b.DomDepth > a.DomDepth)
                b = _f.Blocks[b.IDom];
            return a == b;
        }

        private void Loops()
        {
            for (int i = 0; i < RpoCount; i++)
            {
                Rpo[i].LoopDepth = 0;
                Rpo[i].LoopHead = -1;
            }
            // Изнутри наружу: заголовки внутренних циклов стоят в обходе позже.
            Stack<int> work = _work;
            for (int i = RpoCount - 1; i >= 0; i--)
            {
                Block head = Rpo[i];
                foreach (int p in head.Preds)
                {
                    if (_f.Blocks[p].Rpo >= head.Rpo && Dominates(head, _f.Blocks[p]))
                        work.Push(p);
                }
                if (work.Count == 0)
                    continue;
                bool self = false;
                while (work.TryPop(out int id))
                {
                    // Блок уже внутри вложенного цикла: поднимаемся к его самому внешнему заголовку.
                    Block b = _f.Blocks[id];
                    while (b.LoopHead >= 0 && b != head && b.LoopHead != head.Id)
                        b = _f.Blocks[b.LoopHead];
                    if (b == head)
                    {
                        self = true;
                        continue;
                    }
                    if (b.LoopHead == head.Id)
                        continue;
                    b.LoopHead = head.Id;
                    foreach (int p in b.Preds)
                        work.Push(p);
                }
                _ = self;
                head.IsLoopHead = true;
            }
            for (int i = 0; i < RpoCount; i++)
            {
                Block b = Rpo[i];
                int outer = b.LoopHead >= 0 ? _f.Blocks[b.LoopHead].LoopDepth : 0;
                b.LoopDepth = b.IsLoopHead ? outer + 1 : outer;
            }
        }

        /// <summary>Входит ли блок в цикл с этим заголовком.</summary>
        public bool InLoop(Block b, Block head)
        {
            while (b != head)
            {
                if (b.LoopHead < 0)
                    return false;
                b = _f.Blocks[b.LoopHead];
            }
            return true;
        }

        /// <summary>Порядок блоков в готовом коде: тело, потом фанклеты; внутри каждого сначала горячее.</summary>
        public Block[] Layout()
        {
            Order([]);
            var order = new Block[RpoCount];
            int count = 0;
            // Тело метода и каждый фанклет лежат сплошными кусками.
            var funclets = new List<int> { 0 };
            for (int i = 0; i < RpoCount; i++)
            {
                if (!funclets.Contains(Rpo[i].Funclet))
                    funclets.Add(Rpo[i].Funclet);
            }
            funclets.Sort();
            foreach (int funclet in funclets)
            {
                int start = count;
                for (int pass = 0; pass < 2; pass++)
                {
                    for (int i = 0; i < RpoCount; i++)
                    {
                        Block b = Rpo[i];
                        if (b.Funclet == funclet && b.Cold == (pass == 1) && !(i == 0 && pass == 1))
                            order[count++] = b;
                        else if (i == 0 && pass == 0 && funclet == 0 && b.Cold)
                            order[count++] = b;
                    }
                }
                // Вход в фанклет обязан стоять первым.
                for (int i = start; i < count; i++)
                {
                    if (funclet != 0 && order[i].IsHandlerEntry && i != start)
                    {
                        Block entry = order[i];
                        Array.Copy(order, start, order, start + 1, i - start);
                        order[start] = entry;
                    }
                }
            }
            Rotate(order, count);
            for (int i = 0; i < count; i++)
                order[i].Order = i;
            return order;
        }

        // Цикл с проверкой наверху: проверка переносится под тело, и на каждом шаге остаётся один переход вместо двух.
        private void Rotate(Block[] order, int count)
        {
            for (int i = 1; i < count; i++)
                order[i].Order = i;
            order[0].Order = 0;
            for (int i = count - 1; i > 0; i--)
            {
                Block head = order[i];
                if (!head.IsLoopHead || head.Cold || _f.Ins[head.Last].Op != Op.Br || head.IsHandlerEntry)
                    continue;
                int end = i;
                while (end + 1 < count && order[end + 1].Funclet == head.Funclet && order[end + 1].Cold == head.Cold && InLoop(order[end + 1], head))
                    end++;
                if (end == i)
                    continue;
                // Смысл есть, если проверка сама выводит из цикла, а последний блок безусловно идёт к ней.
                bool exits = !InLoop(_f.Blocks[head.Succ[0]], head) || !InLoop(_f.Blocks[head.Succ[1]], head);
                Block last = order[end];
                if (!exits || _f.Ins[last.Last].Op != Op.Jump || last.Succ[0] != head.Id)
                    continue;
                Array.Copy(order, i + 1, order, i, end - i);
                order[end] = head;
            }
        }
    }
}
