// Ветвления: переход, исход которого уже известен на входе, идёт сразу к цели; короткая развилка становится выбором без перехода.
using System;
using System.Collections.Generic;

namespace Sfah.Direct
{
    internal sealed class Branches(Func f, Flow flow)
    {
        private readonly Func _f = f;
        private readonly Flow _flow = flow;
        // Значение нужно за пределами своего блока. Аргумент Phi считается использованным в конце предшественника.
        private bool[] _outside = [];

        public bool Run()
        {
            Outside();
            bool threaded = false;
            foreach (Block b in _flow.Live)
                threaded |= Thread(b);
            if (threaded)
                _flow.Refresh(_f);
            bool converted = false;
            for (int n = _flow.RpoCount - 1; n >= 0; n--)
                converted |= Convert(_flow.Rpo[n]);
            if (converted)
                _flow.Refresh(_f);
            return threaded | converted;
        }

        private void Outside()
        {
            if (_outside.Length < _f.InsCount)
                _outside = new bool[_f.InsCount * 2];
            Array.Clear(_outside, 0, _f.InsCount);
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    ref Ins i = ref _f.Ins[id];
                    if (i.Op == Op.Phi)
                    {
                        Span<int> args = _f.Phi(id);
                        for (int k = 0; k < args.Length; k++)
                        {
                            if (_f.Ins[args[k]].Block != b.Preds[k])
                                _outside[args[k]] = true;
                        }
                        continue;
                    }
                    int count = Operands.Count(i);
                    for (int k = 0; k < count; k++)
                    {
                        int op = Operands.At(ref i, k);
                        if (op != 0 && _f.Ins[op].Block != b.Id)
                            _outside[op] = true;
                    }
                }
            }
        }

        // ---------- Известный исход ----------

        /// <summary>В блоке только Phi, сравнение с константой и переход. С входа, где Phi — константа, можно идти сразу по нужной ветви.</summary>
        private bool Thread(Block j)
        {
            if (Flow.IsRoot(j) || j.IsLoopHead || !j.Reachable || j.Last == 0 || _f.Ins[j.Last].Op != Op.Br || j.First == 0 || _f.Ins[j.First].Op != Op.Phi || j.Preds.Count < 2)
                return false;
            int count = 0;
            for (int id = j.First; id != j.Last; id = _f.Ins[id].Next)
            {
                ref Ins i = ref _f.Ins[id];
                if (_outside[id] || ++count > 8 || i.Op is not (Op.Phi or Op.Const or Op.Cmp or Op.Zext8) || i.Op == Op.Cmp && i.Cond.IsFloatCond())
                    return false;
            }
            bool any = false;
            for (int k = j.Preds.Count - 1; k >= 0 && j.Preds.Count > 1; k--)
            {
                if (!Known(j, _f.Ins[j.Last].A, k, out long taken))
                    continue;
                Block p = _f.Blocks[j.Preds[k]], to = _f.Blocks[j.Succ[taken != 0 ? 0 : 1]];
                if (p == j || to == j || to.IsLoopHead || Flow.IsRoot(to) || to.Preds.Contains(p.Id) || to.Funclet != p.Funclet || p.Try != j.Try || _f.Ins[p.Last].Op is not (Op.Jump or Op.Br))
                    continue;
                int from = to.Preds.IndexOf(j.Id);
                if (from < 0)
                    continue;
                for (int id = to.First; id != 0 && _f.Ins[id].Op == Op.Phi; id = _f.Ins[id].Next)
                {
                    int value = _f.Phi(id)[from];
                    if (_f.Ins[value].Block == j.Id)
                    {
                        if (_f.Ins[value].Op == Op.Phi)
                        {
                            value = _f.Phi(value)[k];
                        }
                        else
                        {
                            if (!Known(j, value, k, out long result))
                                throw new InvalidOperationException("неизвестное значение на известном пути");
                            int copy = _f.NewIns(Op.Const, _f.Ins[value].Ty);
                            _f.Ins[copy].Imm = result;
                            _f.InsertBefore(p.Last, copy);
                            value = copy;
                        }
                    }
                    int old = _f.Ins[id].A, args = _f.Ins[id].B;
                    int fresh = _f.NewPhiArgs(args + 1);
                    _f.PhiArgs.AsSpan(old, args).CopyTo(_f.PhiArgs.AsSpan(fresh));
                    _f.PhiArgs[fresh + args] = value;
                    (_f.Ins[id].A, _f.Ins[id].B) = (fresh, args + 1);
                }
                to.Preds.Add(p.Id);
                Replace(p, j.Id, to.Id);
                Drop(j, k);
                any = true;
            }
            return any;
        }

        private bool Known(Block j, int id, int pred, out long value)
        {
            ref Ins i = ref _f.Ins[id];
            value = i.Imm;
            if (i.Op == Op.Const)
                return true;
            if (i.Block != j.Id)
                return false;
            switch (i.Op)
            {
                case Op.Phi:
                {
                    ref Ins arg = ref _f.Ins[_f.Phi(id)[pred]];
                    value = arg.Imm;
                    return arg.Op == Op.Const;
                }
                case Op.Zext8:
                    if (!Known(j, i.A, pred, out value))
                        return false;
                    value = (byte)value;
                    return true;
                case Op.Cmp:
                {
                    if (!Known(j, i.A, pred, out long a) || !Known(j, i.B, pred, out long b) || !(_f.Ins[i.A].Ty is Ty.I32 or Ty.I64))
                        return false;
                    if (_f.Ins[i.A].Ty == Ty.I32)
                        (a, b) = ((int)a, (int)b);
                    ulong ua = _f.Ins[i.A].Ty == Ty.I32 ? (uint)a : (ulong)a, ub = _f.Ins[i.A].Ty == Ty.I32 ? (uint)b : (ulong)b;
                    bool? result = i.Cond switch
                    {
                        Cond.Eq => a == b, Cond.Ne => a != b, Cond.Lt => a < b, Cond.Le => a <= b, Cond.Gt => a > b, Cond.Ge => a >= b,
                        Cond.LtU => ua < ub, Cond.LeU => ua <= ub, Cond.GtU => ua > ub, Cond.GeU => ua >= ub, _ => null,
                    };
                    value = result == true ? 1 : 0;
                    return result != null;
                }
            }
            return false;
        }

        private static void Replace(Block from, int old, int now)
        {
            int[] succ = [.. from.Succ];
            for (int k = 0; k < succ.Length; k++)
            {
                if (succ[k] == old)
                    succ[k] = now;
            }
            from.Succ = succ;
        }

        // Убирает вход вместе с аргументами Phi.
        private void Drop(Block b, int pred)
        {
            for (int id = b.First; id != 0 && _f.Ins[id].Op == Op.Phi; id = _f.Ins[id].Next)
            {
                Span<int> args = _f.Phi(id);
                args[(pred + 1)..].CopyTo(args[pred..]);
                _f.Ins[id].B--;
            }
            b.Preds.RemoveAt(pred);
        }

        // ---------- Выбор без перехода ----------

        private const int MaxArms = 3;

        /// <summary>Обе ветви коротки, ничего не читают и сходятся: считаются обе, а нужное берёт cmov.</summary>
        private bool Convert(Block b)
        {
            if (b.Cold || !b.Reachable || b.Last == 0 || _f.Ins[b.Last].Op != Op.Br || b.Succ.Length != 2 || b.Succ[0] == b.Succ[1])
                return false;
            int cond = _f.Ins[b.Last].A;
            if (_f.Ins[cond].Op != Op.Cmp || _f.Ins[cond].Cond is Cond.FEq or Cond.FNe)
                return false;
            Block yes = _f.Blocks[b.Succ[0]], no = _f.Blocks[b.Succ[1]];
            int cost = 0;
            if (Returns(yes) && Returns(no))
                return Merge(b, yes, no);
            bool yesArm = Arm(b, yes, ref cost), noArm = Arm(b, no, ref cost);
            Block join;
            if (yesArm && noArm && yes.Succ[0] == no.Succ[0])
                join = _f.Blocks[yes.Succ[0]];
            else if (yesArm && yes.Succ[0] == no.Id)
                (join, noArm) = (no, false);
            else if (noArm && no.Succ[0] == yes.Id)
                (join, yesArm) = (yes, false);
            else
                return false;
            if (join == b || Flow.IsRoot(join) || join.Funclet != b.Funclet || join.IsLoopHead || cost > MaxArms || b.IsLoopHead || b.LoopHead >= 0)
                return false;
            int first = join.Preds.IndexOf(yesArm ? yes.Id : b.Id), second = join.Preds.IndexOf(noArm ? no.Id : b.Id), picks = 0;
            for (int id = join.First; id != 0 && _f.Ins[id].Op == Op.Phi; id = _f.Ins[id].Next)
            {
                Span<int> args = _f.Phi(id);
                if (args[first] == args[second])
                    continue;
                if (_f.Ins[id].Ty is not (Ty.I32 or Ty.I64) || ++picks > 2)
                    return false;
            }
            if (picks == 0)
                return false;
            if (yesArm)
                Lift(yes, b);
            if (noArm)
                Lift(no, b);
            for (int id = join.First; id != 0 && _f.Ins[id].Op == Op.Phi; id = _f.Ins[id].Next)
            {
                (int x, int y) = (_f.Phi(id)[first], _f.Phi(id)[second]);
                if (x == y)
                    continue;
                int pick = _f.NewIns(Op.Select, _f.Ins[id].Ty);
                ref Ins s = ref _f.Ins[pick];
                (s.A, s.B, s.C) = (cond, x, y);
                _f.InsertBefore(b.Last, pick);
                _f.Phi(id)[first] = pick;
            }
            Drop(join, second);
            if (second < first)
                first--;
            join.Preds[first] = b.Id;
            ref Ins jump = ref _f.Ins[b.Last];
            (jump.Op, jump.A) = (Op.Jump, 0);
            b.Succ = [join.Id];
            foreach (Block arm in (ReadOnlySpan<Block>)[yes, no])
            {
                if (arm == join)
                    continue;
                arm.Preds.Clear();
                arm.Succ = [];
                arm.Reachable = false;
            }
            return true;
        }

        private bool Returns(Block arm) => arm.Last != 0 && _f.Ins[arm.Last].Op == Op.Ret && _f.Ins[arm.Last].A != 0 && _f.Ins[arm.Last].B == 0;

        // Обе ветви возвращают короткое значение: возврат один, значение выбирает cmov.
        private bool Merge(Block b, Block yes, Block no)
        {
            int cost = 0, x = _f.Ins[yes.Last].A, y = _f.Ins[no.Last].A;
            if (!Arm(b, yes, ref cost, Op.Ret) || !Arm(b, no, ref cost, Op.Ret) || cost > MaxArms
                || _f.Ins[x].Ty is not (Ty.I32 or Ty.I64) || _f.Ins[x].Ty != _f.Ins[y].Ty)
                return false;
            Lift(yes, b);
            Lift(no, b);
            ref Ins end = ref _f.Ins[b.Last];
            int pick = x;
            if (x != y)
            {
                int cond = end.A;
                pick = _f.NewIns(Op.Select, _f.Ins[x].Ty);
                ref Ins s = ref _f.Ins[pick];
                (s.A, s.B, s.C) = (cond, x, y);
                _f.InsertBefore(b.Last, pick);
            }
            ref Ins ret = ref _f.Ins[b.Last];
            (ret.Op, ret.A) = (Op.Ret, pick);
            b.Succ = [];
            foreach (Block arm in (ReadOnlySpan<Block>)[yes, no])
            {
                arm.Preds.Clear();
                arm.Reachable = false;
            }
            return true;
        }

        private bool Arm(Block b, Block arm, ref int cost, Op end = Op.Jump)
        {
            if (arm.Preds.Count != 1 || arm.Cold || Flow.IsRoot(arm) || arm.Try != b.Try || arm.Handler != b.Handler || arm.Funclet != b.Funclet || arm.Last == 0 || _f.Ins[arm.Last].Op != end)
                return false;
            int own = 0;
            for (int id = arm.First; id != arm.Last; id = _f.Ins[id].Next)
            {
                ref Ins i = ref _f.Ins[id];
                if (Lowering.IsLeaf(i.Op))
                    continue;
                if (i.Op is not (Op.Add or Op.Sub or Op.And or Op.Or or Op.Xor or Op.Shl or Op.Shr or Op.Sar or Op.Neg or Op.Not or Op.Sext8 or Op.Sext16 or Op.Sext32 or Op.Zext8 or Op.Zext16 or Op.Zext32 or Op.Trunc or Op.Mov or Op.Lea or Op.Select or Op.Cmp)
                    || i.Ty is not (Ty.I32 or Ty.I64) || ++own > MaxArms)
                    return false;
            }
            cost += own;
            return true;
        }

        private void Lift(Block arm, Block to)
        {
            for (int id = arm.First; id != arm.Last;)
            {
                int next = _f.Ins[id].Next;
                _f.Remove(id, keep: true);
                _f.InsertBefore(to.Last, id);
                id = next;
            }
        }
    }
}
