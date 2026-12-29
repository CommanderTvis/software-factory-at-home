// Подготовка к распределению регистров: слияние инструкций, константы у места использования, деление критических рёбер.
using System;
using System.Collections.Generic;

namespace Sfah.Direct
{
    internal sealed class Lowering(Func f, Flow flow)
    {
        private readonly Func _f = f;
        private readonly Flow _flow = flow;
        private int[] _flagUses = [];

        public static bool IsLeaf(Op op) => op is Op.Const or Op.ConstF or Op.ConstV or Op.SymAddr or Op.LclAddr;

        public void Run()
        {
            SplitEdges();
            PlainIndexes();
            NullChecks();
            if (_flagUses.Length < _f.InsCount)
                _flagUses = new int[_f.InsCount * 2];
            else
                Array.Clear(_flagUses, 0, _f.InsCount);
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    ref Ins i = ref _f.Ins[id];
                    if (IsLeaf(i.Op))
                        i.Flags |= InsFlags.Folded;
                    if (i.Op is Op.Br or Op.CheckOvf or Op.Select)
                        _flagUses[i.A]++;
                }
            }
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0;)
                {
                    int next = _f.Ins[id].Next;
                    Lower(id);
                    id = next;
                }
            }
        }

        // Переход из блока с двумя выходами в блок с несколькими входами: перестановкам Phi нужно своё место.
        private void SplitEdges()
        {
            bool any = false;
            foreach (Block b in _flow.Live.ToArray())
            {
                if (b.Succ.Length < 2 || !_flow.Normal(b))
                    continue;
                for (int k = 0; k < b.Succ.Length; k++)
                {
                    Block to = _f.Blocks[b.Succ[k]];
                    if (to.Preds.Count < 2)
                        continue;
                    Block edge = _f.NewBlock();
                    edge.Try = b.Try;
                    edge.Handler = b.Handler;
                    edge.IsFilter = b.IsFilter;
                    edge.Funclet = b.Funclet;
                    edge.IlOffset = b.IlOffset;
                    edge.Cold = b.Cold || to.Cold;
                    edge.Succ = [to.Id];
                    int jump = _f.NewIns(Op.Jump, Ty.Void);
                    _f.Append(edge, jump);
                    int old = to.Id;
                    for (int j = k; j < b.Succ.Length; j++)
                    {
                        if (b.Succ[j] == old)
                            b.Succ[j] = edge.Id;
                    }
                    // Одинаковых входов от switch может быть несколько: остаётся один.
                    int first = to.Preds.IndexOf(b.Id);
                    to.Preds[first] = edge.Id;
                    any = true;
                }
            }
            if (any)
                _flow.Refresh(_f);
        }

        /// <summary>Адрес вызова, прочитанный только ради него, читает сама инструкция call.</summary>
        private void TargetInMemory(CallInfo call, int id)
        {
            ref Ins l = ref _f.Ins[call.TargetVal];
            if (l.Op != Op.Load || l.Mem != Mem.I64 || l.Uses != 1 || l.B != 0 || l.Has(InsFlags.Volatile) || l.Block != _f.Ins[id].Block || Leaf(l.A) || l.Imm != (int)l.Imm)
                return;
            // Прыжок читает адрес, когда кадра уже нет.
            if (call.Jump && _f.Ins[l.A].Op == Op.LclAddr)
                return;
            bool safe = l.Has(InsFlags.NonFaulting);
            int steps = 0;
            for (int k = l.Next; k != id; k = _f.Ins[k].Next)
            {
                ref Ins m = ref _f.Ins[k];
                if (k == 0 || ++steps > 16 || m.Op is Op.Store or Op.StoreRef or Op.CopyBlk or Op.ZeroBlk or Op.Call or Op.TlsAddr || Operands.HasEffect(m) && (!safe || m.Op is not (Op.Load or Op.NullCheck or Op.BoundsCheck)))
                    return;
            }
            int old = call.TargetVal;
            (call.Kind, call.TargetVal, call.TargetDisp) = (CallKind.IndirectMem, l.A, (int)l.Imm);
            _f.Remove(old);
        }

        /// <summary>Проверка на null, за которой сразу идёт обращение по тому же адресу, не нужна: упадёт само обращение.</summary>
        private void NullChecks()
        {
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0;)
                {
                    int next = _f.Ins[id].Next;
                    if (_f.Ins[id].Op == Op.NullCheck && Covered(id))
                        _f.Remove(id);
                    id = next;
                }
            }
        }

        private bool Covered(int check)
        {
            int at = _f.Ins[check].A, steps = 0;
            for (int id = _f.Ins[check].Next; id != 0 && ++steps < 12; id = _f.Ins[id].Next)
            {
                ref Ins i = ref _f.Ins[id];
                if (i.Op is Op.Load or Op.Store && i.A == at && i.B == 0 && i.Imm is >= 0 and < 2048 && !i.Has(InsFlags.Volatile))
                {
                    if (i.Op == Op.Load && i.Uses == 0)
                        return false;
                    i.Flags &= ~InsFlags.NonFaulting;
                    return true;
                }
                if (Operands.HasEffect(i) || i.Op is Op.Br or Op.Jump or Op.Switch)
                    return false;
            }
            return false;
        }

        private bool[] _clean = [];

        /// <summary>
        /// Индекс, посчитанный 32-битной командой, уже дополнен нулями: в адресе он годится без отдельного расширения.
        /// Части адреса всегда в регистрах, а из кадра 32-битное значение читается тоже 32-битной командой.
        /// </summary>
        private void PlainIndexes()
        {
            bool found = false;
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0 && !found; id = _f.Ins[id].Next)
                    found = _f.Ins[id].Op is Op.Load or Op.Store or Op.Lea or Op.StoreRef && _f.Ins[id].B != 0 && _f.Ins[_f.Ins[id].B].Op == Op.Zext32;
            }
            if (!found)
                return;
            if (_clean.Length < _f.InsCount)
                _clean = new bool[_f.InsCount * 2];
            var phis = new List<int>();
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    ref Ins i = ref _f.Ins[id];
                    _clean[id] = i.Ty == Ty.I32 && i.Op switch
                    {
                        Op.Const => i.Imm >= 0,
                        Op.Load or Op.Add or Op.Sub or Op.Mul or Op.And or Op.Or or Op.Xor or Op.Shl or Op.Shr or Op.Sar or Op.Neg or Op.Not or Op.Zext8 or Op.Zext16 or Op.Phi => true,
                        _ => false,
                    };
                    if (i.Op == Op.Phi && _clean[id])
                        phis.Add(id);
                }
            }
            for (bool changed = true; changed;)
            {
                changed = false;
                foreach (int id in phis)
                {
                    if (!_clean[id])
                        continue;
                    foreach (int arg in _f.Phi(id))
                    {
                        if (!_clean[arg])
                        {
                            _clean[id] = false;
                            changed = true;
                            break;
                        }
                    }
                }
            }
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    ref Ins i = ref _f.Ins[id];
                    if (i.Op is not (Op.Load or Op.Store or Op.Lea or Op.StoreRef) || i.B == 0)
                        continue;
                    ref Ins wide = ref _f.Ins[i.B];
                    int narrow = wide.A;
                    if (wide.Op != Op.Zext32 || !_clean[narrow] || _f.Ins[narrow].Op == Op.Const)
                        continue;
                    int old = i.B;
                    i.B = narrow;
                    if (wide.Uses == ushort.MaxValue)
                        continue;
                    if (--wide.Uses == 0)
                        _f.Remove(old);
                    else if (_f.Ins[narrow].Uses < ushort.MaxValue)
                        _f.Ins[narrow].Uses++;
                }
            }
        }

        private int Clone(int id, int before)
        {
            Ins copy = _f.Ins[id];
            int n = _f.NewIns(copy.Op, copy.Ty);
            ref Ins i = ref _f.Ins[n];
            i.Sub = copy.Sub;
            i.A = copy.A;
            i.Imm = copy.Imm;
            i.Sym = copy.Sym;
            i.Flags = copy.Flags & ~InsFlags.Folded;
            i.Uses = 1;
            _f.InsertBefore(before, n);
            return n;
        }

        private bool Leaf(int id) => id != 0 && IsLeaf(_f.Ins[id].Op) && _f.Ins[id].Has(InsFlags.Folded);

        public static bool IsImm(in Ins i) => i.Op == Op.Const && (i.Ty == Ty.I32 || i.Imm == (int)i.Imm);

        private int InReg(int id, int user) => Leaf(id) ? Clone(id, user) : id;

        /// <summary>Правый операнд: короткая константа и дробная из памяти годятся как есть.</summary>
        private int Right(int id, int user)
        {
            if (!Leaf(id))
                return id;
            ref Ins i = ref _f.Ins[id];
            return IsImm(i) || i.Op == Op.ConstF ? id : Clone(id, user);
        }

        private int LeftValue(int id, int user) => Leaf(id) && _f.Ins[id].Op != Op.ConstF ? Clone(id, user) : id;

        private void Address(int id, int user)
        {
            int a = _f.Ins[id].A, b = _f.Ins[id].B;
            if (Leaf(a) && !(_f.Ins[a].Op == Op.LclAddr || (_f.Ins[a].Op == Op.SymAddr && b == 0)))
            {
                // Не одним выражением: Clone может переложить Ins в новый массив, и запись осталась бы в старом.
                int copy = Clone(a, user);
                _f.Ins[id].A = copy;
            }
            if (Leaf(b))
            {
                int copy = Clone(b, user);
                _f.Ins[id].B = copy;
            }
        }

        private void Lower(int id)
        {
            ref Ins i = ref _f.Ins[id];
            switch (i.Op)
            {
                case Op.Load:
                    Address(id, id);
                    return;
                case Op.Store:
                {
                    Address(id, id);
                    i = ref _f.Ins[id];
                    if (Rmw(id))
                        return;
                    if (Leaf(i.C) && !(IsImm(_f.Ins[i.C]) && !i.Mem.ToTy().IsXmm()))
                    {
                        // Дробный ноль пишется как целый.
                        ref Ins c = ref _f.Ins[i.C];
                        if (c.Op == Op.ConstF && (c.Ty == Ty.F32 || c.Imm == 0))
                        {
                            int bits = _f.NewIns(Op.Const, c.Ty == Ty.F32 ? Ty.I32 : Ty.I64);
                            _f.Ins[bits].Imm = c.Ty == Ty.F32 ? (int)c.Imm : 0;
                            _f.Ins[bits].Flags = InsFlags.Folded;
                            _f.Ins[bits].Uses = 1;
                            _f.InsertBefore(id, bits);
                            i = ref _f.Ins[id];
                            i.Sub = (byte)(i.Mem == Mem.F32 ? Mem.I32 : Mem.I64);
                            i.C = bits;
                            return;
                        }
                        int value = Clone(i.C, id);
                        _f.Ins[id].C = value;
                    }
                    return;
                }
                case Op.StoreRef:
                    Address(id, id);
                    return;
                case Op.CopyBlk:
                    if (Leaf(i.A) && _f.Ins[i.A].Op == Op.Const)
                        i.A = Clone(i.A, id);
                    i = ref _f.Ins[id];
                    if (Leaf(i.B) && _f.Ins[i.B].Op == Op.Const)
                    {
                        int c = Clone(i.B, id);
                        _f.Ins[id].B = c;
                    }
                    return;
                case Op.ZeroBlk: case Op.NullCheck: case Op.Xchg: case Op.Xadd: case Op.CmpXchg: case Op.LockAnd: case Op.LockOr: case Op.LockXor:
                {
                    if (Leaf(i.A) && _f.Ins[i.A].Op != Op.LclAddr)
                    {
                        int a = Clone(i.A, id);
                        _f.Ins[id].A = a;
                    }
                    if (_f.Ins[id].Op == Op.CmpXchg)
                    {
                        int b = InReg(_f.Ins[id].B, id);
                        _f.Ins[id].B = b;
                    }
                    return;
                }
                case Op.Lea:
                {
                    int a = Leaf(i.A) && _f.Ins[i.A].Op == Op.LclAddr ? i.A : InReg(i.A, id);
                    _f.Ins[id].A = a;
                    int b = InReg(_f.Ins[id].B, id);
                    _f.Ins[id].B = b;
                    return;
                }
                case Op.Add: case Op.And: case Op.Or: case Op.Xor: case Op.Mul: case Op.AddOvf: case Op.MulOvf: case Op.AddOvfU:
                case Op.FAdd: case Op.FMul:
                {
                    int a = LeftValue(i.A, id);
                    _f.Ins[id].A = a;
                    int b = Right(_f.Ins[id].B, id);
                    _f.Ins[id].B = b;
                    if (!FoldLoad(b, id) && FoldLoad(a, id))
                    {
                        // Перестановка слагаемых: в памяти может лежать только правое.
                        ref Ins me = ref _f.Ins[id];
                        if (Leaf(me.B))
                            _f.Ins[me.A].Flags &= ~InsFlags.Folded;
                        else
                            (me.A, me.B) = (me.B, me.A);
                    }
                    return;
                }
                case Op.Sub: case Op.SubOvf: case Op.SubOvfU: case Op.FSub: case Op.FDiv: case Op.FMin: case Op.FMax:
                {
                    if (Leaf(i.A) && _f.Ins[i.A].Op is not (Op.ConstF or Op.Const))
                    {
                        int a = Clone(i.A, id);
                        _f.Ins[id].A = a;
                    }
                    int b = Right(_f.Ins[id].B, id);
                    _f.Ins[id].B = b;
                    FoldLoad(b, id);
                    return;
                }
                case Op.Div: case Op.DivU: case Op.Rem: case Op.RemU: case Op.MulHi: case Op.MulHiU: case Op.MulOvfU:
                {
                    int b = InReg(i.B, id);
                    _f.Ins[id].B = b;
                    return;
                }
                case Op.Cmp:
                    Compare(id);
                    return;
                case Op.BoundsCheck:
                {
                    // Константа справа: при постоянном индексе операнды меняются местами уже при выпуске.
                    if (Leaf(i.A) && Leaf(i.B))
                    {
                        int a = Clone(i.A, id);
                        _f.Ins[id].A = a;
                    }
                    i = ref _f.Ins[id];
                    if (!Leaf(i.B) && _f.Ins[i.B].Op == Op.Load)
                        FoldLoad(i.B, id);
                    return;
                }
                case Op.Br: case Op.CheckOvf:
                    if (Leaf(i.A))
                    {
                        int a = Clone(i.A, id);
                        _f.Ins[id].A = a;
                    }
                    return;
                case Op.Select:
                {
                    int a = InReg(i.A, id);
                    _f.Ins[id].A = a;
                    int b = InReg(_f.Ins[id].B, id);
                    _f.Ins[id].B = b;
                    if (Leaf(_f.Ins[id].C) && _f.Ins[_f.Ins[id].C].Op != Op.Const)
                    {
                        int c = Clone(_f.Ins[id].C, id);
                        _f.Ins[id].C = c;
                    }
                    return;
                }
                case Op.Switch:
                {
                    int wide = _f.NewIns(Op.Zext32, Ty.I64);
                    int from = InReg(_f.Ins[id].A, id);
                    _f.Ins[wide].A = from;
                    _f.Ins[wide].Uses = 1;
                    _f.InsertBefore(id, wide);
                    _f.Ins[id].A = wide;
                    return;
                }
                case Op.Sext8: case Op.Sext16: case Op.Sext32: case Op.Zext8: case Op.Zext16: case Op.Zext32:
                case Op.Neg: case Op.Not: case Op.Popcnt: case Op.Lzcnt: case Op.Tzcnt: case Op.Bsf: case Op.Bsr: case Op.Bswap: case Op.Bswap16:
                case Op.I2F: case Op.L2F: case Op.U2F: case Op.UL2F:
                {
                    int a = InReg(i.A, id);
                    _f.Ins[id].A = a;
                    if (_f.Ins[id].Op is Op.Sext32 or Op.I2F or Op.L2F or Op.Popcnt)
                        FoldLoad(a, id);
                    return;
                }
                case Op.FSqrt: case Op.F2F:
                    FoldLoad(i.A, id);
                    return;
                case Op.Call:
                {
                    var call = (CallInfo)i.Sym;
                    if (call.Kind == CallKind.Indirect)
                        TargetInMemory(call, id);
                    if (Leaf(call.TargetVal) && call.Kind == CallKind.IndirectMem)
                        call.TargetVal = Clone(call.TargetVal, id);
                    return;
                }
            }
        }

        private void Compare(int id)
        {
            ref Ins i = ref _f.Ins[id];
            if (i.Cond.IsFloatCond())
            {
                // ucomisd отвечает прямо только на «больше»: «меньше» — это переставленные операнды.
                if (i.Cond is Cond.FLt or Cond.FLe or Cond.FGtU or Cond.FGeU)
                {
                    (i.A, i.B) = (i.B, i.A);
                    i.Sub = (byte)i.Cond.Swap();
                }
                int x = InReg(i.A, id);
                _f.Ins[id].A = x;
                if (_f.Ins[id].Uses == 1)
                    FoldLoad(_f.Ins[id].B, id);
            }
            else
            {
                int x = InReg(i.A, id);
                _f.Ins[id].A = x;
                int y = Right(_f.Ins[id].B, id);
                _f.Ins[id].B = y;
                i = ref _f.Ins[id];
                ref Ins a = ref _f.Ins[x];
                bool constant = Leaf(y);
                if (constant && _f.Ins[y].Imm == 0 && i.Cond is Cond.Eq or Cond.Ne && a.Op == Op.And && a.Uses == 1 && _f.Ins[y].Imm == 0 && Leaf(y) && Same(x, id))
                {
                    // Проверка битов одной инструкцией test.
                    a.Flags |= InsFlags.Folded;
                }
                else if (i.Uses == 1)
                {
                    if (constant)
                    {
                        // Однобайтовая инструкция приняла бы 0x80 и выше за отрицательное. Оба числа неотрицательны, поэтому сравнение без знака даёт то же.
                        if (FoldLoad(x, id, _f.Ins[y].Imm) && _f.Ins[x].Mem == Mem.U8)
                            _f.Ins[id].Sub = (byte)_f.Ins[id].Cond.Unsigned();
                    }
                    else if (!FoldLoad(y, id) && FoldLoad(x, id))
                    {
                        i = ref _f.Ins[id];
                        (i.A, i.B) = (i.B, i.A);
                        i.Sub = (byte)i.Cond.Swap();
                    }
                }
            }
            i = ref _f.Ins[id];
            if (_flagUses[id] == i.Uses)
                i.Flags |= InsFlags.Folded;
        }

        private bool Same(int a, int b) => _f.Ins[a].Block == _f.Ins[b].Block;

        /// <summary>Чтение, нужное только этой инструкции, становится её операндом в памяти.</summary>
        private bool FoldLoad(int load, int user, long imm = -1)
        {
            ref Ins l = ref _f.Ins[load];
            if (load == 0 || l.Op != Op.Load || l.Uses != 1 || l.Has(InsFlags.Volatile) || !Same(load, user))
                return false;
            if (l.Mem is Mem.U8 && imm is >= 0 and < 128)
            {
                // Байт сравнивается с константой прямо в памяти.
            }
            else if (l.Mem is not (Mem.I32 or Mem.I64 or Mem.Ref or Mem.ByRef or Mem.F32 or Mem.F64))
            {
                return false;
            }
            bool safe = l.Has(InsFlags.NonFaulting);
            int steps = 0;
            // Сравнение может выполниться позже, у самого перехода: до него тоже не должно быть записей.
            int stop = user;
            if (_f.Ins[user].Op == Op.Cmp && _flagUses[user] == _f.Ins[user].Uses)
            {
                stop = _f.Blocks[_f.Ins[user].Block].Last;
                bool found = false;
                for (int id = _f.Ins[user].Next; id != 0; id = _f.Ins[id].Next)
                {
                    if (_f.Ins[id].Op is Op.Br or Op.CheckOvf or Op.Select && _f.Ins[id].A == user)
                    {
                        stop = id;
                        found = true;
                        break;
                    }
                }
                if (!found)
                    return false;
            }
            for (int id = l.Next; id != stop; id = _f.Ins[id].Next)
            {
                if (id == 0 || ++steps > 24)
                    return false;
                ref Ins m = ref _f.Ins[id];
                if (id == user)
                    continue;
                if (m.Op is Op.Store or Op.StoreRef or Op.CopyBlk or Op.ZeroBlk or Op.Call or Op.TlsAddr || (Operands.HasEffect(m) && (!safe || m.Op is not (Op.Load or Op.NullCheck or Op.BoundsCheck or Op.CheckOvf))))
                    return false;
            }
            l.Flags |= InsFlags.Folded;
            return true;
        }

        // x += y прямо в памяти.
        private bool Rmw(int id)
        {
            ref Ins s = ref _f.Ins[id];
            if (s.Mem is not (Mem.I32 or Mem.I64) || s.Has(InsFlags.Volatile))
                return false;
            ref Ins op = ref _f.Ins[s.C];
            if (op.Op is not (Op.Add or Op.Sub or Op.And or Op.Or or Op.Xor) || op.Uses != 1 || op.Block != s.Block)
                return false;
            // Сложение могло уже забрать это чтение правым операндом: возвращаем его налево.
            bool swapped = op.B != 0 && _f.Ins[op.B].Op == Op.Load && _f.Ins[op.B].Has(InsFlags.Folded) && op.Op != Op.Sub;
            int from = swapped ? op.B : op.A, other = swapped ? op.A : op.B;
            ref Ins l = ref _f.Ins[from];
            if (l.Op != Op.Load || l.Uses != 1 || l.Has(InsFlags.Volatile) || l.Has(InsFlags.Folded) != swapped || l.Sub != s.Sub || l.Imm != s.Imm || l.Scale != s.Scale || l.Block != s.Block || !SameAddress(l.A, s.A) || l.B != s.B)
                return false;
            for (int at = l.Next; at != id; at = _f.Ins[at].Next)
            {
                if (at == 0)
                    return false;
                if (at != s.C && Operands.HasEffect(_f.Ins[at]))
                    return false;
            }
            // Правый операнд уже мог стать операндом в памяти: двух памятей в одной инструкции не бывает.
            if (_f.Ins[other].Has(InsFlags.Folded) && !(IsLeaf(_f.Ins[other].Op) && IsImm(_f.Ins[other])))
                return false;
            (op.A, op.B) = (from, other);
            l.Flags |= InsFlags.Folded;
            op.Flags |= InsFlags.Folded;
            return true;
        }

        private bool SameAddress(int a, int b)
        {
            if (a == b)
                return true;
            ref Ins x = ref _f.Ins[a];
            ref Ins y = ref _f.Ins[b];
            return x.Op == Op.LclAddr && y.Op == Op.LclAddr && x.A == y.A && x.Imm == y.Imm;
        }
    }

    /// <summary>Какие значения и в каком виде читает инструкция после слияния.</summary>
    internal ref struct UseList(Func f, Span<(int Value, byte Rule)> buffer)
    {
        /// <summary>Нужен регистр. Late: значение нужно до самого конца, регистр результата его не затрёт.</summary>
        public const byte Reg = 1, Late = 2;

        private readonly Func _f = f;
        private readonly Span<(int Value, byte Rule)> _buffer = buffer;
        public int Count;

        public readonly ReadOnlySpan<(int Value, byte Rule)> Items => _buffer[..Count];

        private void Use(int id, byte rule)
        {
            if (id == 0)
                return;
            ref Ins i = ref _f.Ins[id];
            if (i.Has(InsFlags.Folded))
            {
                if (Lowering.IsLeaf(i.Op))
                    return;
                if (i.Op == Op.Load)
                    Address(i, (byte)(rule & Late));
                else if (i.Op == Op.Cmp)
                    Compare(i, (byte)(rule & Late));
                else
                    throw new InvalidOperationException("слитая инструкция " + i.Op);
                return;
            }
            _buffer[Count++] = (id, rule);
        }

        private void Address(in Ins i, byte late)
        {
            Use(i.A, (byte)(Reg | late));
            Use(i.B, (byte)(Reg | late));
        }

        private void Compare(in Ins i, byte late)
        {
            ref Ins a = ref _f.Ins[i.A];
            if (a.Op == Op.And && a.Has(InsFlags.Folded))
            {
                Pair(a.A, a.B, late);
                return;
            }
            Pair(i.A, i.B, late);
        }

        // Из двух операндов в памяти может быть только один.
        private void Pair(int a, int b, byte late)
        {
            bool otherInCode = _f.Ins[b].Has(InsFlags.Folded) && Lowering.IsImm(_f.Ins[b]);
            Use(a, otherInCode ? late : (byte)(Reg | late));
            bool memory = _f.Ins[a].Has(InsFlags.Folded) && _f.Ins[a].Op == Op.Load;
            Use(b, memory ? (byte)(Reg | late) : late);
        }

        public static int Capacity(in Ins i) => i.Op == Op.Call ? ((CallInfo)i.Sym).ArgCount * 2 + 4 : 8;

        public void Collect(int id)
        {
            ref Ins i = ref _f.Ins[id];
            switch (i.Op)
            {
                case Op.RetHi:
                    // Берёт не значение вызова, а соседний регистр.
                    return;
                case Op.Load:
                    Address(i, 0);
                    return;
                case Op.Store:
                {
                    ref Ins c = ref _f.Ins[i.C];
                    Address(i, 0);
                    if (c.Has(InsFlags.Folded) && !Lowering.IsLeaf(c.Op))
                        Use(c.B, Reg);
                    else
                        Use(i.C, Reg);
                    return;
                }
                case Op.StoreRef:
                    Address(i, 0);
                    Use(i.C, 0);
                    return;
                case Op.CopyBlk:
                    Use(i.A, Reg | Late);
                    Use(i.B, Reg | Late);
                    return;
                case Op.ZeroBlk: case Op.NullCheck: case Op.Switch:
                    Use(i.A, Reg);
                    return;
                case Op.Lea:
                    Address(i, 0);
                    return;
                case Op.Sub: case Op.SubOvf: case Op.SubOvfU: case Op.FSub: case Op.FDiv: case Op.FMin: case Op.FMax:
                    Use(i.A, 0);
                    Use(i.B, Late);
                    return;
                case Op.Div: case Op.DivU: case Op.Rem: case Op.RemU: case Op.MulHi: case Op.MulHiU: case Op.MulOvfU:
                    Use(i.A, 0);
                    Use(i.B, Late);
                    return;
                case Op.BoundsCheck: case Op.Cmp:
                    if (i.Op == Op.BoundsCheck && _f.Ins[i.A].Has(InsFlags.Folded) && Lowering.IsLeaf(_f.Ins[i.A].Op))
                        Use(i.B, 0);
                    else if (i.Op == Op.Cmp)
                        Compare(i, 0);
                    else
                        Pair(i.A, i.B, 0);
                    return;
                case Op.Br: case Op.CheckOvf:
                    Use(i.A, Reg);
                    return;
                case Op.Select:
                    Use(i.A, Reg);
                    Use(i.B, Late);
                    Use(i.C, 0);
                    return;
                case Op.Xchg: case Op.Xadd:
                    Use(i.A, Reg | Late);
                    Use(i.B, 0);
                    return;
                case Op.CmpXchg:
                    Use(i.A, Reg | Late);
                    Use(i.B, Reg | Late);
                    Use(i.C, 0);
                    return;
                case Op.LockAnd: case Op.LockOr: case Op.LockXor:
                    Use(i.A, Reg);
                    Use(i.B, Reg);
                    return;
                case Op.Call:
                {
                    var call = (CallInfo)i.Sym;
                    Use(call.CellVal, 0);
                    Use(call.TargetVal, 0);
                    for (int k = 0; k < call.ArgCount; k++)
                        Use(call.Args[k].Val, call.Args[k].Place == ArgPlace.StackCopy ? Reg : (byte)0);
                    return;
                }
                case Op.Hw:
                    Use(i.A, Hw.Form(i) == HwForm.Bmi ? Reg : (byte)0);
                    Use(i.B, Hw.LateRight(i) || i.C != 0 ? Late : (byte)0);
                    Use(i.C, Late);
                    return;
                default:
                {
                    int count = Operands.Count(i);
                    for (int k = 0; k < count; k++)
                        Use(Operands.At(ref i, k), 0);
                    return;
                }
            }
        }
    }
}
