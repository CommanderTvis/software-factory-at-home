// Переменные: что можно держать в регистрах, разбор структур на поля, построение SSA.
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Sfah.Direct
{
    internal sealed class Locals(Func f, Flow flow)
    {
        private const int MaxSplit = 8;

        private readonly Func _f = f;
        private readonly Flow _flow = flow;
        private byte[] _state = [];
        private int[] _dense = [];
        private readonly List<int> _promoted = [];
        // Раскладка на части, если она не та, что у типа.
        private readonly Dictionary<int, Leaf[]> _layout = [];

        // Состояния переменной при разборе.
        private const byte Direct = 0, Split = 1, Memory = 2;

        // ---------- Первый проход: скаляры, адрес которых никто не брал ----------

        public void PromotePlain()
        {
            Ready();
            Exposure();
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    ref Ins i = ref _f.Ins[id];
                    Check(ref i);
                    if (i.Op == Op.LclAddr)
                        _state[i.A] = Memory;
                }
            }
            for (int v = 0; v < _f.VarCount; v++)
            {
                ref Var var = ref _f.Vars[v];
                if (var.Ty == Ty.Struct || var.Pinned || var.Incoming)
                    _state[v] = Memory;
            }
            BuildSsa();
        }

        // Кому отдан адрес, решается заново и до каждого прохода оптимизатора: иначе вызов не портил бы прочитанное.
        private void Exposure()
        {
            for (int v = 0; v < _f.VarCount; v++)
                _f.Vars[v].Exposed = false;
        }

        private void Ready()
        {
            if (_state.Length < _f.VarCount)
                _state = new byte[_f.VarCount * 2];
            Array.Clear(_state, 0, _f.VarCount);
        }

        // ---------- Второй проход: структуры и переменные, к которым обращаются по адресу ----------

        public void PromoteFields()
        {
            Ready();
            Exposure();
            int before = _f.VarCount;
            bool any = false;
            Wide();
            for (int v = 0; v < before; v++)
            {
                ref Var var = ref _f.Vars[v];
                bool fit = !var.Pinned && !var.Done && Parts(v) is { Length: > 0 and <= MaxSplit };
                _state[v] = fit ? Split : Memory;
            }
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                    Check(ref _f.Ins[id]);
            }
            for (int v = 0; v < before; v++)
            {
                if (_state[v] != Split || !_f.Vars[v].Seen)
                    continue;
                any = true;
                Leaf[] leaves = Parts(v);
                int first = _f.VarCount;
                foreach (Leaf leaf in leaves)
                {
                    int field = _f.NewVar(leaf.Mem.ToTy(), null);
                    ref Var n = ref _f.Vars[field];
                    n.Mem = leaf.Mem;
                    n.Parent = v;
                    n.ParentOffset = leaf.Offset;
                }
                _f.Vars[v].FirstField = first;
                _f.Vars[v].FieldCount = leaves.Length;
            }
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0;)
                {
                    int next = _f.Ins[id].Next;
                    Rewrite(id);
                    id = next;
                }
            }
            if (!any)
                return;
            // Аргумент, пришедший в стеке: поля читаются из кадра вызывающего один раз при входе.
            int at = _f.Blocks[0].First;
            for (int v = 0; v < before; v++)
            {
                if (_state[v] != Split || !_f.Vars[v].Incoming || !_f.Vars[v].Seen)
                    continue;
                for (int k = 0; k < _f.Vars[v].FieldCount; k++)
                {
                    int field = _f.Vars[v].FirstField + k;
                    int addr = Before(at, Op.LclAddr, Ty.I64);
                    _f.Ins[addr].A = v;
                    int load = Before(at, Op.Load, _f.Vars[field].Ty);
                    ref Ins l = ref _f.Ins[load];
                    l.A = addr;
                    l.Imm = _f.Vars[field].ParentOffset;
                    l.Sub = (byte)_f.Vars[field].Mem;
                    l.Flags = InsFlags.NonFaulting;
                    int store = Before(at, Op.StVar, Ty.Void);
                    _f.Ins[store].A = field;
                    _f.Ins[store].C = load;
                    _f.Ins[store].Sub = (byte)_f.Vars[field].Mem;
                }
            }
            int old = _state.Length;
            if (old < _f.VarCount)
                Array.Resize(ref _state, _f.VarCount * 2);
            for (int v = 0; v < _f.VarCount; v++)
                _state[v] = v < before ? Memory : Direct;
            BuildSsa();
        }

        private bool IsLocal(int id, out int var, out long offset)
        {
            ref Ins i = ref _f.Ins[id];
            var = i.A;
            offset = i.Imm;
            return id != 0 && i.Op == Op.LclAddr;
        }

        private void Check(ref Ins i)
        {
            switch (i.Op)
            {
                case Op.LdVar:
                    _f.Vars[i.A].Seen = true;
                    return;
                case Op.StVar:
                    _f.Vars[i.A].Seen = true;
                    Expose(i.C);
                    return;
                case Op.LclAddr: case Op.NullCheck:
                    return;
                case Op.Load:
                    if (i.B == 0 && IsLocal(i.A, out int v, out long at))
                        Access(v, at + i.Imm, i.Mem, true);
                    else
                    {
                        Expose(i.A);
                        Expose(i.B);
                    }
                    return;
                case Op.Store: case Op.StoreRef:
                    if (i.B == 0 && IsLocal(i.A, out v, out at))
                        Access(v, at + i.Imm, i.Mem, false);
                    else
                    {
                        Expose(i.A);
                        Expose(i.B);
                    }
                    Expose(i.C);
                    return;
                case Op.CopyBlk:
                {
                    var type = (TypeInfo)i.Sym;
                    Leaf[] parts = Parts(type, i.A, i.B);
                    BlockSide(i.A, type, parts, false);
                    BlockSide(i.B, type, parts, true);
                    return;
                }
                case Op.ZeroBlk:
                    BlockSide(i.A, (TypeInfo)i.Sym, Parts((TypeInfo)i.Sym, i.A, 0), false);
                    return;
                case Op.Call:
                    var call = (CallInfo)i.Sym;
                    Expose(call.TargetVal);
                    Expose(call.CellVal);
                    foreach (ref CallArg arg in call.Args.AsSpan(0, call.ArgCount))
                    {
                        if (arg.Place == ArgPlace.StackCopy)
                            BlockSide(arg.Val, arg.Type, Parts(arg.Type, arg.Val, 0), true);
                        else
                            Expose(arg.Val);
                    }
                    return;
                case Op.Phi:
                    for (int k = 0; k < i.B; k++)
                        Expose(_f.PhiArgs[i.A + k]);
                    return;
                default:
                    for (int k = 0; k < 3; k++)
                        Expose(Operands.At(ref i, k));
                    return;
            }
        }

        // ---------- Шестнадцать байт одним регистром ----------

        private Leaf[] Parts(int v) => _layout.TryGetValue(v, out Leaf[] own) ? own : _f.Vars[v].Type?.Leaves;

        /// <summary>Какими частями копировать структуру: так, как разложена переменная хотя бы с одной стороны.</summary>
        private Leaf[] Parts(TypeInfo type, int dst, int src)
        {
            if (_layout.Count == 0)
                return type.Leaves;
            foreach (int side in (ReadOnlySpan<int>)[dst, src])
            {
                if (!IsLocal(side, out int v, out long at) || !_layout.TryGetValue(v, out Leaf[] own))
                    continue;
                if (at == 0 && type.Size == _f.Vars[v].Type.Size)
                    return own;
                var parts = new List<Leaf>();
                foreach (Leaf leaf in own)
                {
                    if (leaf.Offset >= at && leaf.Offset + leaf.Mem.Size() <= at + type.Size)
                        parts.Add(new Leaf { Offset = (int)(leaf.Offset - at), Mem = leaf.Mem });
                    else if (leaf.Offset < at + type.Size && leaf.Offset + leaf.Mem.Size() > at)
                        return type.Leaves;
                }
                return [.. parts];
            }
            return type.Leaves;
        }

        private static bool Lane(Mem whole, long at, Mem mem) =>
            whole == Mem.V128 && mem is Mem.F32 or Mem.F64 or Mem.I32 or Mem.I64 && at >= 0 && at % mem.Size() == 0 && at + mem.Size() <= 16;

        /// <summary>Структура, к которой обращаются по 16 байт, раскладывается не на поля, а на такие куски. Копия наследует раскладку того, с чем она связана.</summary>
        private void Wide()
        {
            _layout.Clear();
            Dictionary<int, HashSet<int>> wide = null;
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    ref Ins i = ref _f.Ins[id];
                    if (i.Op is Op.Load or Op.Store && i.Mem == Mem.V128 && i.B == 0 && IsLocal(i.A, out int v, out long at) && Mergeable(v, at + i.Imm))
                        Mark(ref wide, v, (int)(at + i.Imm));
                }
            }
            if (wide == null)
                return;
            for (int round = 0, changed = 1; changed != 0 && round < 8; round++)
            {
                changed = 0;
                foreach (Block b in _flow.Live)
                {
                    for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                    {
                        ref Ins i = ref _f.Ins[id];
                        if (i.Op != Op.CopyBlk || !IsLocal(i.A, out int dst, out long to) || !IsLocal(i.B, out int src, out long from))
                            continue;
                        int size = ((TypeInfo)i.Sym).Size;
                        changed += Spread(ref wide, src, from, dst, to, size) + Spread(ref wide, dst, to, src, from, size);
                    }
                }
            }
            foreach ((int v, HashSet<int> chunks) in wide)
            {
                int[] starts = [.. chunks];
                Array.Sort(starts);
                var leaves = new List<Leaf>();
                int next = 0;
                bool good = true;
                foreach (Leaf leaf in _f.Vars[v].Type.Leaves)
                {
                    while (next < starts.Length && leaf.Offset >= starts[next] + 16)
                        next++;
                    if (next < starts.Length && leaf.Offset >= starts[next])
                    {
                        if (leaf.Offset == starts[next])
                            leaves.Add(new Leaf { Offset = starts[next], Mem = Mem.V128 });
                    }
                    else
                    {
                        leaves.Add(leaf);
                    }
                }
                for (int k = 1; k < starts.Length; k++)
                    good &= starts[k] >= starts[k - 1] + 16;
                if (good)
                    _layout[v] = [.. leaves];
            }
        }

        private static void Mark(ref Dictionary<int, HashSet<int>> wide, int v, int at)
        {
            wide ??= [];
            if (!wide.TryGetValue(v, out HashSet<int> chunks))
                wide[v] = chunks = [];
            chunks.Add(at);
        }

        private int Spread(ref Dictionary<int, HashSet<int>> wide, int from, long fromAt, int to, long toAt, int size)
        {
            if (from == to || !wide.TryGetValue(from, out HashSet<int> chunks))
                return 0;
            int count = 0;
            foreach (int chunk in chunks)
            {
                long at = chunk - fromAt + toAt;
                if (chunk < fromAt || chunk + 16 > fromAt + size || !Mergeable(to, at) || wide.TryGetValue(to, out HashSet<int> own) && own.Contains((int)at))
                    continue;
                Mark(ref wide, to, (int)at);
                count++;
            }
            return count;
        }

        // Кусок состоит из целых полей без ссылок и без дыр в начале.
        private bool Mergeable(int v, long at)
        {
            if (_f.Vars[v].Pinned || _f.Vars[v].Done || _f.Vars[v].Type is not { Ty: Ty.Struct, Leaves: { } leaves })
                return false;
            bool start = false;
            int covered = 0;
            foreach (Leaf leaf in leaves)
            {
                int size = leaf.Mem.Size();
                if (leaf.Offset + size <= at || leaf.Offset >= at + 16)
                    continue;
                if (leaf.Offset < at || leaf.Offset + size > at + 16 || leaf.Mem is Mem.Ref or Mem.ByRef)
                    return false;
                start |= leaf.Offset == at;
                covered += size;
            }
            return start && covered == 16;
        }

        private int Hardware(int at, HwForm form, SseOp op, Ty ty, int a, int b = 0, int imm = -1) =>
            Add(at, Op.Hw, ty, a, b, imm: Hw.Pack(op, imm), sub: (byte)form);

        private int Extract(int at, int vector, int offset, Mem mem)
        {
            int index = offset / mem.Size();
            if (mem is Mem.F32 or Mem.F64)
            {
                if (index != 0)
                    vector = Hardware(at, HwForm.Unary, SseOp.Pshufd, Ty.V128, vector, imm: mem == Mem.F64 ? 0xEE : index);
                return Hardware(at, HwForm.Cast, 0, mem.ToTy(), vector);
            }
            bool wide = mem == Mem.I64;
            return index == 0
                ? Hardware(at, HwForm.ToGpr, wide ? SseOp.Movd64Mr : SseOp.Movd32Mr, mem.ToTy(), vector)
                : Hardware(at, HwForm.ToGpr, wide ? SseOp.Pextrq : SseOp.Pextrd, mem.ToTy(), vector, imm: index);
        }

        private int Insert(int at, int vector, int offset, Mem mem, int value)
        {
            int index = offset / mem.Size();
            switch (mem)
            {
                case Mem.F32: return Hardware(at, HwForm.Binary, SseOp.Insertps, Ty.V128, vector, Hardware(at, HwForm.Cast, 0, Ty.V128, value), index << 4);
                case Mem.F64:
                    return Hardware(at, HwForm.Binary, index == 0 ? SseOp.MovsdMerge : SseOp.Punpcklqdq, Ty.V128, vector, Hardware(at, HwForm.Cast, 0, Ty.V128, value));
                default: return Hardware(at, HwForm.Insert, mem == Mem.I64 ? SseOp.Pinsrq : SseOp.Pinsrd, Ty.V128, vector, value, index);
            }
        }

        private void Expose(int id)
        {
            if (!IsLocal(id, out int v, out _))
                return;
            _state[v] = Memory;
            _f.Vars[v].Escapes = _f.Vars[v].Exposed = true;
        }

        private void Access(int v, long offset, Mem mem, bool load)
        {
            _f.Vars[v].Seen = true;
            if (_state[v] == Split && !Fits(Parts(v), offset, mem, load))
                _state[v] = Memory;
        }

        // Обращение должно покрывать поля целиком, а не резать их.
        private static bool Fits(Leaf[] leaves, long offset, Mem mem, bool load)
        {
            int size = mem.Size(), covered = 0;
            foreach (Leaf leaf in leaves)
            {
                int leafSize = leaf.Mem.Size();
                if (leaf.Offset + leafSize <= offset || leaf.Offset >= offset + size)
                    continue;
                if (Lane(leaf.Mem, offset - leaf.Offset, mem))
                    return true;
                if (leaf.Offset < offset || leaf.Offset + leafSize > offset + size)
                    return false;
                if (leafSize == size)
                    return !(leaf.Mem.ToTy().IsVector() ^ mem.ToTy().IsVector());
                // Собрать можно только целые и дробные не длиннее слова, ссылки не делятся.
                if (size > 8 || leaf.Mem is Mem.Ref or Mem.ByRef || mem is Mem.Ref or Mem.ByRef)
                    return false;
                covered++;
            }
            return covered != 0 || load;
        }

        private void BlockSide(int addr, TypeInfo type, Leaf[] parts, bool load)
        {
            if (!IsLocal(addr, out int v, out long at))
            {
                return;
            }
            _f.Vars[v].Seen = true;
            if (_state[v] != Split)
                return;
            if (parts == null || parts.Length > MaxSplit * 2)
            {
                _state[v] = Memory;
                return;
            }
            // Каждое поле переменной внутри копируемого участка должно попасть под какое-то поле копии.
            foreach (Leaf leaf in parts)
            {
                if (!Fits(Parts(v), at + leaf.Offset, leaf.Mem, load))
                {
                    _state[v] = Memory;
                    return;
                }
            }
            foreach (Leaf own in Parts(v))
            {
                long rel = own.Offset - at;
                if (rel < 0 || rel >= type.Size)
                    continue;
                bool found = false;
                foreach (Leaf leaf in parts)
                    found |= rel >= leaf.Offset && rel < leaf.Offset + leaf.Mem.Size();
                if (!found)
                {
                    _state[v] = Memory;
                    return;
                }
            }
        }

        private int Before(int at, Op op, Ty ty)
        {
            int id = _f.NewIns(op, ty);
            _f.InsertBefore(at, id);
            return id;
        }

        private int Add(int at, Op op, Ty ty, int a = 0, int b = 0, int c = 0, long imm = 0, byte sub = 0, InsFlags flags = 0, object sym = null)
        {
            int id = Before(at, op, ty);
            ref Ins i = ref _f.Ins[id];
            (i.A, i.B, i.C, i.Imm, i.Sub, i.Flags, i.Sym) = (a, b, c, imm, sub, flags, sym);
            return id;
        }

        private void Rewrite(int id)
        {
            ref Ins i = ref _f.Ins[id];
            switch (i.Op)
            {
                case Op.LdVar:
                {
                    int v = i.A;
                    if (_state[v] == Split)
                    {
                        i.A = _f.Vars[v].FirstField;
                    }
                    else if (v < _f.VarCount)
                    {
                        int addr = Add(id, Op.LclAddr, Ty.I64, v);
                        ref Ins l = ref _f.Ins[id];
                        l.Op = Op.Load;
                        l.A = addr;
                        l.Flags |= InsFlags.NonFaulting;
                    }
                    return;
                }
                case Op.StVar:
                {
                    int v = i.A;
                    if (_state[v] == Split)
                    {
                        i.A = _f.Vars[v].FirstField;
                    }
                    else
                    {
                        int addr = Add(id, Op.LclAddr, Ty.I64, v);
                        ref Ins l = ref _f.Ins[id];
                        l.Op = Op.Store;
                        l.A = addr;
                        l.Flags |= InsFlags.NonFaulting;
                    }
                    return;
                }
                case Op.Load:
                    if (i.B == 0 && IsLocal(i.A, out int lv, out long at) && _state[lv] == Split)
                    {
                        Ty ty = i.Ty;
                        int value = ReadPart(id, lv, at + i.Imm, i.Mem);
                        ref Ins l = ref _f.Ins[id];
                        (l.Op, l.A, l.B, l.C, l.Imm, l.Sub, l.Flags, l.Ty) = (Op.Mov, value, 0, 0, 0, 0, 0, ty);
                    }
                    return;
                case Op.Store: case Op.StoreRef:
                    if (i.B == 0 && IsLocal(i.A, out int sv, out at))
                    {
                        if (_state[sv] == Split)
                        {
                            WritePart(id, sv, at + i.Imm, i.Mem, i.C);
                            _f.Remove(id);
                        }
                        else
                        {
                            i.Op = Op.Store;
                        }
                    }
                    return;
                case Op.NullCheck:
                    if (IsLocal(i.A, out _, out _))
                        _f.Remove(id);
                    return;
                case Op.ZeroBlk:
                    if (IsLocal(i.A, out int zv, out at) && _state[zv] == Split)
                    {
                        long size = i.Imm;
                        for (int k = 0; k < _f.Vars[zv].FieldCount; k++)
                        {
                            int field = _f.Vars[zv].FirstField + k;
                            if (_f.Vars[field].ParentOffset < at || _f.Vars[field].ParentOffset >= at + size)
                                continue;
                            Ty ty = _f.Vars[field].Ty;
                            int zero = Add(id, ty.IsFloat() ? Op.ConstF : ty.IsVector() ? Op.ConstV : Op.Const, ty);
                            Add(id, Op.StVar, Ty.Void, field, c: zero, sub: (byte)_f.Vars[field].Mem);
                        }
                        _f.Remove(id);
                    }
                    return;
                case Op.CopyBlk:
                    CopyParts(id);
                    return;
                case Op.Call:
                    StackParts(id);
                    return;
            }
        }

        private void CopyParts(int id)
        {
            Ins i = _f.Ins[id];
            bool dstSplit = IsLocal(i.A, out int dv, out long dat) && _state[dv] == Split;
            bool srcSplit = IsLocal(i.B, out int sv, out long sat) && _state[sv] == Split;
            if (!dstSplit && !srcSplit)
                return;
            var type = (TypeInfo)i.Sym;
            Leaf[] parts = Parts(type, i.A, i.B);
            Span<int> values = stackalloc int[parts.Length];
            InsFlags read = i.Flags & (InsFlags.NonFaulting | InsFlags.Volatile);
            for (int k = 0; k < values.Length; k++)
            {
                Leaf leaf = parts[k];
                values[k] = srcSplit
                    ? ReadPart(id, sv, sat + leaf.Offset, leaf.Mem)
                    : Add(id, Op.Load, leaf.Mem.ToTy(), i.B, imm: leaf.Offset, sub: (byte)leaf.Mem, flags: k == 0 ? read : read | (leaf.Offset < 2048 ? InsFlags.NonFaulting : 0));
            }
            bool stack = i.Has(InsFlags.Stack) || IsLocal(i.A, out _, out _);
            for (int k = 0; k < values.Length; k++)
            {
                Leaf leaf = parts[k];
                if (dstSplit)
                {
                    WritePart(id, dv, dat + leaf.Offset, leaf.Mem, values[k]);
                    continue;
                }
                bool barrier = leaf.Mem == Mem.Ref && !stack && _f.Ins[values[k]].Op != Op.Const;
                InsFlags flags = i.Flags & (InsFlags.NonFaulting | InsFlags.Volatile);
                if (barrier && _f.Ins[i.A].Ty != Ty.Ref)
                    flags |= InsFlags.CheckedBarrier;
                Add(id, barrier ? Op.StoreRef : Op.Store, Ty.Void, i.A, c: values[k], imm: leaf.Offset, sub: (byte)leaf.Mem, flags: flags);
            }
            _f.Remove(id);
        }

        // Структура в стеке вызова: разобранная кладётся туда по полям.
        private void StackParts(int id)
        {
            var call = (CallInfo)_f.Ins[id].Sym;
            for (int k = call.ArgCount - 1; k >= 0; k--)
            {
                CallArg arg = call.Args[k];
                if (arg.Place != ArgPlace.StackCopy || !IsLocal(arg.Val, out int v, out long at) || _state[v] != Split)
                    continue;
                bool first = true;
                foreach (Leaf leaf in Parts(arg.Type, arg.Val, 0))
                {
                    int value = ReadPart(id, v, at + leaf.Offset, leaf.Mem);
                    var part = new CallArg { Val = value, Ty = leaf.Mem.ToTy(), Mem = leaf.Mem, Place = ArgPlace.Stack, Loc = arg.Loc + leaf.Offset };
                    if (first)
                    {
                        call.Args[k] = part;
                    }
                    else
                    {
                        call.Add(value, part.Ty, ArgPlace.Stack, part.Loc);
                        call.Args[call.ArgCount - 1].Mem = leaf.Mem;
                    }
                    first = false;
                }
            }
        }

        private int ReadPart(int at, int v, long offset, Mem mem)
        {
            int size = mem.Size(), result = 0;
            Ty ty = mem.ToTy();
            for (int k = 0; k < _f.Vars[v].FieldCount; k++)
            {
                int field = _f.Vars[v].FirstField + k;
                Var var = _f.Vars[field];
                int leafSize = var.Mem.Size();
                if (var.ParentOffset + leafSize <= offset || var.ParentOffset >= offset + size)
                    continue;
                int value = Add(at, Op.LdVar, var.Ty, field, sub: (byte)var.Mem);
                if (leafSize == size)
                    return Convert(at, value, var.Mem, mem);
                if (var.Mem == Mem.V128)
                    return Extract(at, value, (int)(offset - var.ParentOffset), mem);
                // Собираем слово из соседних полей.
                int shift = (int)(var.ParentOffset - offset) * 8;
                if (var.Ty == Ty.F32)
                    value = Add(at, Op.Bits, Ty.I32, value);
                if (leafSize < 4)
                    value = Add(at, leafSize == 1 ? Op.Zext8 : Op.Zext16, Ty.I32, value);
                if (size == 8)
                {
                    value = Add(at, Op.Zext32, Ty.I64, value);
                    if (shift != 0)
                        value = Add(at, Op.Shl, Ty.I64, value, Add(at, Op.Const, Ty.I32, imm: shift));
                    result = result == 0 ? value : Add(at, Op.Or, Ty.I64, result, value);
                }
                else
                {
                    if (shift != 0)
                        value = Add(at, Op.Shl, Ty.I32, value, Add(at, Op.Const, Ty.I32, imm: shift));
                    result = result == 0 ? value : Add(at, Op.Or, Ty.I32, result, value);
                }
            }
            if (result == 0)
                return Add(at, ty.IsFloat() ? Op.ConstF : ty.IsVector() ? Op.ConstV : Op.Const, ty);
            if (ty is Ty.F32 or Ty.F64)
                return Add(at, Op.Bits, ty, result);
            if (mem is Mem.I16 or Mem.U16)
                return Add(at, mem == Mem.I16 ? Op.Sext16 : Op.Zext16, Ty.I32, result);
            return result;
        }

        /// <summary>То же содержимое того же размера, но прочитанное как другой тип.</summary>
        private int Convert(int at, int value, Mem from, Mem to)
        {
            if (from == to)
                return value;
            Ty a = from.ToTy(), b = to.ToTy();
            if (a.IsFloat() != b.IsFloat())
                return Add(at, Op.Bits, b, value);
            if (a.IsVector() || (a == b && a.IsFloat()))
                return value;
            Op op = to switch { Mem.I8 => Op.Sext8, Mem.U8 => Op.Zext8, Mem.I16 => Op.Sext16, Mem.U16 => Op.Zext16, _ => Op.Mov };
            return op == Op.Mov && a == b ? value : Add(at, op, b, value);
        }

        private void WritePart(int at, int v, long offset, Mem mem, int value)
        {
            int size = mem.Size();
            for (int k = 0; k < _f.Vars[v].FieldCount; k++)
            {
                int field = _f.Vars[v].FirstField + k;
                Var var = _f.Vars[field];
                int leafSize = var.Mem.Size();
                if (var.ParentOffset + leafSize <= offset || var.ParentOffset >= offset + size)
                    continue;
                int part = value;
                if (var.Mem == Mem.V128 && size < 16)
                {
                    part = Insert(at, Add(at, Op.LdVar, var.Ty, field, sub: (byte)var.Mem), (int)(offset - var.ParentOffset), mem, value);
                }
                else if (leafSize == size)
                {
                    part = Convert(at, value, mem, var.Mem);
                }
                else
                {
                    Ty wide = size == 8 ? Ty.I64 : Ty.I32;
                    if (mem.ToTy().IsFloat())
                        part = Add(at, Op.Bits, wide, part);
                    int shift = (int)(var.ParentOffset - offset) * 8;
                    if (shift != 0)
                        part = Add(at, Op.Shr, wide, part, Add(at, Op.Const, Ty.I32, imm: shift));
                    if (wide == Ty.I64)
                        part = Add(at, Op.Trunc, Ty.I32, part);
                    if (var.Ty == Ty.F32)
                        part = Add(at, Op.Bits, Ty.F32, part);
                }
                Add(at, Op.StVar, Ty.Void, field, c: part, sub: (byte)var.Mem);
            }
        }

        // ---------- SSA ----------

        private int _words;
        private ulong[] _use = [], _def = [], _in = [], _out = [];

        private Span<ulong> Row(ulong[] table, Block b) => table.AsSpan(b.Rpo * _words, _words);
        private static bool Has(ReadOnlySpan<ulong> set, int k) => (set[k >> 6] >> (k & 63) & 1) != 0;
        private static void Set(Span<ulong> set, int k) => set[k >> 6] |= 1UL << (k & 63);

        private void BuildSsa()
        {
            _promoted.Clear();
            if (_dense.Length < _f.VarCount)
                _dense = new int[_f.VarCount * 2];
            for (int v = 0; v < _f.VarCount; v++)
            {
                _dense[v] = -1;
                if (_state[v] == Direct && !_f.Vars[v].Done)
                {
                    _dense[v] = _promoted.Count;
                    _promoted.Add(v);
                    _f.Vars[v].Done = true;
                    _f.Vars[v].InMemory = false;
                }
            }
            if (_promoted.Count == 0)
                return;
            Liveness();
            ReadOnlySpan<Block> live = _flow.Live;

            // Нужное обработчику дублируется в кадр при каждой записи.
            foreach (Block b in live)
            {
                if (!b.IsHandlerEntry && !b.ReloadsFrame)
                    continue;
                Span<ulong> need = Row(_in, b);
                for (int k = 0; k < _promoted.Count; k++)
                {
                    if (Has(need, k))
                        _f.Vars[_promoted[k]].WriteThrough = true;
                }
            }
            PlacePhis(live);
            Rename(live);
        }

        private void Liveness()
        {
            ReadOnlySpan<Block> live = _flow.Live;
            _words = _promoted.Count + 63 >> 6;
            int size = live.Length * _words;
            if (_use.Length < size)
            {
                size *= 2;
                (_use, _def, _in, _out) = (new ulong[size], new ulong[size], new ulong[size], new ulong[size]);
            }
            else
            {
                Array.Clear(_use, 0, size);
                Array.Clear(_def, 0, size);
                Array.Clear(_in, 0, size);
                Array.Clear(_out, 0, size);
            }
            foreach (Block b in live)
            {
                Span<ulong> use = Row(_use, b), def = Row(_def, b);
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    ref Ins i = ref _f.Ins[id];
                    if (i.Op is not (Op.LdVar or Op.StVar))
                        continue;
                    int k = _dense[i.A];
                    if (k < 0)
                        continue;
                    if (i.Op == Op.StVar)
                        Set(def, k);
                    else if (!Has(def, k))
                        Set(use, k);
                }
            }
            bool changed = true;
            while (changed)
            {
                changed = false;
                for (int n = live.Length - 1; n >= 0; n--)
                {
                    Block b = live[n];
                    Span<ulong> o = Row(_out, b), i = Row(_in, b), use = Row(_use, b), def = Row(_def, b);
                    if (_flow.Normal(b))
                    {
                        foreach (int s in b.Succ)
                        {
                            Span<ulong> next = Row(_in, _f.Blocks[s]);
                            for (int w = 0; w < _words; w++)
                                o[w] |= next[w];
                        }
                    }
                    for (int w = 0; w < _words; w++)
                    {
                        ulong value = use[w] | (o[w] & ~def[w]);
                        if (value != i[w])
                        {
                            i[w] = value;
                            changed = true;
                        }
                    }
                }
            }
        }

        private List<int>[] _frontier = [];

        private void PlacePhis(ReadOnlySpan<Block> live)
        {
            // Границы доминирования считаются только для блоков слияния.
            if (_frontier.Length < live.Length)
                _frontier = new List<int>[live.Length * 2];
            for (int n = 0; n < live.Length; n++)
                _frontier[n]?.Clear();
            bool joins = false;
            foreach (Block b in live)
            {
                if (b.Preds.Count < 2)
                    continue;
                joins = true;
                foreach (int p in b.Preds)
                {
                    Block run = _f.Blocks[p];
                    while (run.Id != b.IDom)
                    {
                        List<int> list = _frontier[run.Rpo] ??= [];
                        if (list.Count == 0 || list[^1] != b.Id)
                            list.Add(b.Id);
                        if (run.IDom < 0)
                            break;
                        run = _f.Blocks[run.IDom];
                    }
                }
            }
            if (!joins)
                return;
            int words = live.Length + 63 >> 6;
            var defs = new List<int>[_promoted.Count];
            foreach (Block b in live)
            {
                Span<ulong> def = Row(_def, b);
                for (int w = 0; w < _words; w++)
                {
                    for (ulong bits = def[w]; bits != 0; bits &= bits - 1)
                        (defs[w * 64 + BitOperations.TrailingZeroCount(bits)] ??= []).Add(b.Rpo);
                }
                if (IsReload(b))
                {
                    Span<ulong> need = Row(_in, b);
                    for (int w = 0; w < _words; w++)
                    {
                        for (ulong bits = need[w]; bits != 0; bits &= bits - 1)
                            (defs[w * 64 + BitOperations.TrailingZeroCount(bits)] ??= []).Add(b.Rpo);
                    }
                }
            }
            var placed = new int[live.Length];
            for (int k = 0; k < _promoted.Count; k++)
            {
                List<int> work = defs[k];
                if (work == null)
                    continue;
                for (int n = 0; n < work.Count; n++)
                {
                    if (_frontier[work[n]] is not { } list)
                        continue;
                    foreach (int id in list)
                    {
                        Block join = _f.Blocks[id];
                        if (placed[join.Rpo] == k + 1 || !Has(Row(_in, join), k))
                            continue;
                        placed[join.Rpo] = k + 1;
                        int phi = _f.NewPhi(join, _f.Vars[_promoted[k]].Ty, join.Preds.Count);
                        _f.Ins[phi].Imm = k + 1;
                        _f.Ins[phi].Sub = (byte)_f.Vars[_promoted[k]].Mem;
                        work.Add(join.Rpo);
                    }
                }
            }
        }

        private static bool IsReload(Block b) => b.IsHandlerEntry || b.ReloadsFrame;

        private void Rename(ReadOnlySpan<Block> live)
        {
            int count = _promoted.Count;
            // Значения при выходе из блока: строка наследуется от доминатора. Обход в порядке Rpo видит его первым.
            var top = new int[count];
            var stack = new List<(int K, int Old)>();
            var children = new int[live.Length];
            var sibling = new int[live.Length];
            Array.Fill(children, -1);
            Array.Fill(sibling, -1);
            int roots = -1;
            for (int n = live.Length - 1; n >= 0; n--)
            {
                int dom = live[n].IDom;
                if (dom < 0)
                {
                    sibling[n] = roots;
                    roots = n;
                }
                else
                {
                    int d = _f.Blocks[dom].Rpo;
                    sibling[n] = children[d];
                    children[d] = n;
                }
            }
            var walk = new List<(int Block, int Mark, int Child)>();
            for (int root = roots; root >= 0; root = sibling[root])
            {
                Array.Clear(top);
                stack.Clear();
                Enter(live[root], top, stack);
                walk.Add((root, 0, children[root]));
                while (walk.Count != 0)
                {
                    (int n, int mark, int child) = walk[^1];
                    if (child < 0)
                    {
                        while (stack.Count > mark)
                        {
                            top[stack[^1].K] = stack[^1].Old;
                            stack.RemoveAt(stack.Count - 1);
                        }
                        walk.RemoveAt(walk.Count - 1);
                        continue;
                    }
                    walk[^1] = (n, mark, sibling[child]);
                    int start = stack.Count;
                    Enter(live[child], top, stack);
                    walk.Add((child, start, children[child]));
                }
            }
        }

        private void Enter(Block b, int[] top, List<(int, int)> stack)
        {
            void Define(int k, int value)
            {
                stack.Add((k, top[k]));
                top[k] = value;
            }

            if (IsReload(b))
            {
                Span<ulong> need = Row(_in, b);
                for (int k = 0; k < _promoted.Count; k++)
                {
                    if (!Has(need, k))
                        continue;
                    int v = _promoted[k];
                    int addr = _f.NewIns(Op.LclAddr, Ty.I64);
                    _f.Ins[addr].A = v;
                    int load = _f.NewIns(Op.Load, _f.Vars[v].Ty);
                    _f.Ins[load].A = addr;
                    _f.Ins[load].Sub = (byte)_f.Vars[v].Mem;
                    _f.Ins[load].Flags = InsFlags.NonFaulting;
                    _f.InsertAtStart(b, load);
                    _f.InsertBefore(load, addr);
                    Define(k, load);
                }
            }
            for (int id = b.First; id != 0;)
            {
                int next = _f.Ins[id].Next;
                ref Ins i = ref _f.Ins[id];
                if (i.Op == Op.Phi)
                {
                    if (i.Imm != 0)
                        Define((int)i.Imm - 1, id);
                }
                else if (i.Op == Op.LdVar && _dense[i.A] >= 0)
                {
                    int k = _dense[i.A];
                    Ty ty = i.Ty;
                    if (top[k] == 0)
                        Define(k, Zero(b, _f.Vars[i.A].Ty));
                    i = ref _f.Ins[id];
                    int value = top[k];
                    bool nonNull = i.Has(InsFlags.NonNull);
                    (i.Op, i.A, i.B, i.C, i.Imm, i.Sub, i.Flags, i.Ty) = (Op.Mov, value, 0, 0, 0, 0, nonNull ? InsFlags.NonNull : 0, ty);
                }
                else if (i.Op == Op.StVar && _dense[i.A] >= 0)
                {
                    int k = _dense[i.A], v = i.A, value = i.C;
                    ref Var var = ref _f.Vars[v];
                    Op narrow = var.Mem switch { Mem.I8 => Op.Sext8, Mem.U8 => Op.Zext8, Mem.I16 => Op.Sext16, Mem.U16 => Op.Zext16, _ => Op.Nop };
                    if (narrow != Op.Nop)
                        value = Add(id, narrow, Ty.I32, value);
                    else if (_f.Ins[value].Ty != var.Ty)
                        value = Add(id, Op.Mov, var.Ty, value);
                    if (var.WriteThrough)
                    {
                        int addr = Add(id, Op.LclAddr, Ty.I64, v);
                        Add(id, Op.Store, Ty.Void, addr, c: value, sub: (byte)_f.Vars[v].Mem, flags: InsFlags.NonFaulting | InsFlags.Stack);
                    }
                    Define(k, value);
                    _f.Remove(id);
                }
                id = next;
            }
            if (!_flow.Normal(b))
                return;
            foreach (int s in b.Succ)
            {
                Block to = _f.Blocks[s];
                for (int id = to.First; id != 0 && _f.Ins[id].Op == Op.Phi; id = _f.Ins[id].Next)
                {
                    if (_f.Ins[id].Imm == 0)
                        continue;
                    int k = (int)_f.Ins[id].Imm - 1;
                    if (top[k] == 0)
                        Define(k, Zero(b, _f.Vars[_promoted[k]].Ty));
                    Span<int> args = _f.Phi(id);
                    for (int p = 0; p < args.Length; p++)
                    {
                        if (to.Preds[p] == b.Id)
                            args[p] = top[k];
                    }
                }
            }
        }

        // Чтение до первой записи: такое бывает только у мёртвых путей и у временных, чьё значение не важно.
        private int Zero(Block b, Ty ty)
        {
            int id = _f.NewIns(ty.IsFloat() ? Op.ConstF : ty.IsVector() ? Op.ConstV : Op.Const, ty);
            _f.InsertAtStart(b, id);
            return id;
        }

        /// <summary>Номера переменных в Phi больше не нужны: поле Imm возвращается в ноль.</summary>
        public void ForgetVars()
        {
            foreach (Block b in _flow.Live)
            {
                for (int id = b.First; id != 0 && _f.Ins[id].Op == Op.Phi; id = _f.Ins[id].Next)
                    _f.Ins[id].Imm = 0;
            }
        }
    }
}
